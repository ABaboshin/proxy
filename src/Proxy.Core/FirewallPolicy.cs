using System.Net;
using System.Net.Sockets;

namespace Proxy.Core;

internal enum FirewallLayer
{
    ConnectV4, ConnectV6,
    AcceptV4, AcceptV6,
    PacketV4, PacketV6,
    TransportV4, TransportV6,
    IcmpErrorV4, IcmpErrorV6,
    ForwardV4, ForwardV6
}

internal abstract record FirewallCondition;
internal sealed record LoopbackCondition : FirewallCondition;
internal sealed record InterfaceCondition(ulong Luid) : FirewallCondition;
internal sealed record RemoteNetworkCondition(IPNetwork Network) : FirewallCondition;
internal sealed record ApplicationCondition : FirewallCondition;
internal sealed record ProtocolCondition(byte Protocol) : FirewallCondition;
internal sealed record RemotePortCondition(ushort Port) : FirewallCondition;

internal sealed record FirewallRule(
    FirewallLayer Layer,
    bool Permit,
    byte Weight,
    IReadOnlyList<FirewallCondition> Conditions);

internal sealed record LocalNetwork(IPNetwork Network, ulong InterfaceLuid);

internal static class FirewallPolicy
{
    internal static IReadOnlyList<FirewallRule> Create(
        IPAddress sshAddress, ushort sshPort, IReadOnlyList<LocalNetwork> localNetworks, ulong? tunnelLuid,
        IPAddress? directDnsAddress = null)
    {
        ArgumentNullException.ThrowIfNull(sshAddress);
        ArgumentNullException.ThrowIfNull(localNetworks);
        if (sshPort == 0)
            throw new ArgumentOutOfRangeException(nameof(sshPort));
        if (IPAddress.IsLoopback(sshAddress) || sshAddress.Equals(IPAddress.Any) ||
            sshAddress.Equals(IPAddress.IPv6Any) || sshAddress.Equals(IPAddress.Broadcast) ||
            sshAddress.IsIPv4MappedToIPv6 || sshAddress.IsIPv6Multicast ||
            (sshAddress.AddressFamily == AddressFamily.InterNetwork && sshAddress.GetAddressBytes()[0] >= 224) ||
            (sshAddress.AddressFamily == AddressFamily.InterNetworkV6 && sshAddress.ScopeId != 0))
            throw new ArgumentException("The SSH address must be an unscoped remote IP address.", nameof(sshAddress));
        if (tunnelLuid == 0)
            throw new ArgumentOutOfRangeException(nameof(tunnelLuid));
        if (directDnsAddress is not null && tunnelLuid is null)
            throw new ArgumentException("Direct DNS requires an active tunnel.", nameof(directDnsAddress));

        var rules = new List<FirewallRule>();
        foreach (var ipv6 in new[] { false, true })
        {
            var connect = ipv6 ? FirewallLayer.ConnectV6 : FirewallLayer.ConnectV4;
            var accept = ipv6 ? FirewallLayer.AcceptV6 : FirewallLayer.AcceptV4;
            var packet = ipv6 ? FirewallLayer.PacketV6 : FirewallLayer.PacketV4;
            var transport = ipv6 ? FirewallLayer.TransportV6 : FirewallLayer.TransportV4;
            var icmp = ipv6 ? FirewallLayer.IcmpErrorV6 : FirewallLayer.IcmpErrorV4;
            var forward = ipv6 ? FirewallLayer.ForwardV6 : FirewallLayer.ForwardV4;
            var layers = new[] { connect, accept, packet, transport, icmp };

            foreach (var layer in layers)
            {
                rules.Add(new(layer, false, 0, []));
                rules.Add(new(layer, true, 15, [new LoopbackCondition()]));
                if (tunnelLuid is { } luid)
                    rules.Add(new(layer, true, 15, [new InterfaceCondition(luid)]));
            }
            rules.Add(new(forward, false, 0, []));

            foreach (var lan in localNetworks.Where(x =>
                         (x.Network.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6) == ipv6))
            {
                if (lan.InterfaceLuid == 0 || lan.Network.PrefixLength == 0)
                    throw new ArgumentException("LAN networks must have an interface and a non-default prefix.", nameof(localNetworks));
                foreach (var layer in layers)
                    rules.Add(new(layer, true, 12, [new InterfaceCondition(lan.InterfaceLuid), new RemoteNetworkCondition(lan.Network)]));
            }
            var linkLocalNetworks = ipv6
                ? new[] { IPNetwork.Parse("ff02::/16") }
                : new[] { IPNetwork.Parse("224.0.0.0/24"), IPNetwork.Parse("255.255.255.255/32") };
            foreach (var luid in localNetworks
                         .Where(x => (x.Network.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6) == ipv6)
                         .Select(x => x.InterfaceLuid).Distinct())
            foreach (var network in linkLocalNetworks)
            foreach (var layer in layers)
                rules.Add(new(layer, true, 12, [new InterfaceCondition(luid), new RemoteNetworkCondition(network)]));

            foreach (var layer in new[] { connect, transport })
            {
                rules.Add(new(layer, false, 14, [new ProtocolCondition(6), new RemotePortCondition(53)]));
                rules.Add(new(layer, false, 14, [new ProtocolCondition(17), new RemotePortCondition(53)]));
            }

            if (directDnsAddress is not null &&
                (directDnsAddress.AddressFamily == AddressFamily.InterNetworkV6) == ipv6)
            {
                var server = new IPNetwork(directDnsAddress, ipv6 ? 128 : 32);
                foreach (var luid in localNetworks.Where(x => x.Network.BaseAddress.AddressFamily == directDnsAddress.AddressFamily)
                             .Select(x => x.InterfaceLuid).Distinct())
                {
                    rules.Add(new(packet, true, 15, [new InterfaceCondition(luid), new RemoteNetworkCondition(server)]));
                    foreach (var layer in new[] { connect, transport })
                    foreach (byte protocol in new byte[] { 6, 17 })
                        rules.Add(new(layer, true, 15, [new InterfaceCondition(luid), new RemoteNetworkCondition(server),
                            new ProtocolCondition(protocol), new RemotePortCondition(53)]));
                }
            }

            if ((sshAddress.AddressFamily == AddressFamily.InterNetworkV6) == ipv6)
            {
                var server = new IPNetwork(sshAddress, ipv6 ? 128 : 32);
                rules.Add(new(packet, true, 13, [new RemoteNetworkCondition(server)]));
                rules.Add(new(transport, true, 15,
                    [new RemoteNetworkCondition(server), new ProtocolCondition(6), new RemotePortCondition(sshPort)]));
                IReadOnlyList<FirewallCondition> connectConditions = tunnelLuid is null
                    ? [new ApplicationCondition(), new RemoteNetworkCondition(server),
                        new ProtocolCondition(6), new RemotePortCondition(sshPort)]
                    : [new RemoteNetworkCondition(server), new ProtocolCondition(6), new RemotePortCondition(sshPort)];
                rules.Add(new(connect, true, 15, connectConditions));
            }
        }
        return rules;
    }
}
