using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Proxy.Core;

public sealed record SingBoxConfiguration(
    string InterfaceName,
    string Ipv4Address,
    string Ipv6Address,
    IPAddress SshServerAddress,
    IReadOnlyList<string> LocalNetworkPrefixes,
    int LocalForwardPort,
    Guid RelayUserId,
    IPAddress DnsServer,
    bool Ipv4Only = false)
{
    public string ToJson()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(InterfaceName);
        ArgumentNullException.ThrowIfNull(SshServerAddress);
        ArgumentNullException.ThrowIfNull(LocalNetworkPrefixes);
        ArgumentNullException.ThrowIfNull(DnsServer);
        ValidatePrefix(Ipv4Address, AddressFamily.InterNetwork);
        ValidatePrefix(Ipv6Address, AddressFamily.InterNetworkV6);
        if (LocalForwardPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(LocalForwardPort));
        if (RelayUserId == Guid.Empty)
            throw new ArgumentException("The relay user ID is required.", nameof(RelayUserId));
        if (IPAddress.IsLoopback(SshServerAddress) || SshServerAddress.Equals(IPAddress.Any) ||
            SshServerAddress.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("The SSH server must be a remote IP address.", nameof(SshServerAddress));
        if (IPAddress.IsLoopback(DnsServer) || DnsServer.Equals(IPAddress.Any) ||
            DnsServer.Equals(IPAddress.IPv6Any) || DnsServer.Equals(IPAddress.Broadcast) ||
            DnsServer.IsIPv4MappedToIPv6 || DnsServer.IsIPv6Multicast ||
            (DnsServer.AddressFamily == AddressFamily.InterNetwork && DnsServer.GetAddressBytes()[0] >= 224) ||
            (DnsServer.AddressFamily == AddressFamily.InterNetworkV6 && DnsServer.ScopeId != 0))
            throw new ArgumentException("The DNS server must be an unscoped remote IP address.", nameof(DnsServer));

        foreach (var prefix in LocalNetworkPrefixes)
            ValidatePrefix(prefix, null);

        var hostPrefix = SshServerAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var exclusions = LocalNetworkPrefixes
            .Append($"{SshServerAddress}/{hostPrefix}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var routeRules = new List<object> { new { port = 53, action = "hijack-dns" } };
        if (Ipv4Only)
            routeRules.Add(new { ip_version = 6, action = "reject", no_drop = true });

        var configuration = new
        {
            log = new { level = "info", timestamp = true },
            dns = new
            {
                servers = new[] { new { type = "udp", tag = "direct-dns", server = DnsServer.ToString() } },
                rules = Ipv4Only ? new[] { new { query_type = new[] { "AAAA" }, action = "predefined", rcode = "NOERROR" } } : null,
                final = "direct-dns"
            },
            inbounds = new[]
            {
                new
                {
                    type = "tun",
                    tag = "tun-in",
                    interface_name = InterfaceName,
                    address = new[] { Ipv4Address, Ipv6Address },
                    auto_route = true,
                    strict_route = true,
                    dns_mode = "native",
                    route_exclude_address = exclusions
                }
            },
            outbounds = new[]
            {
                new
                {
                    type = "vless",
                    tag = "ssh-relay",
                    server = "127.0.0.1",
                    server_port = LocalForwardPort,
                    uuid = RelayUserId.ToString(),
                    packet_encoding = "xudp"
                }
            },
            route = new
            {
                rules = routeRules,
                final = "ssh-relay",
                auto_detect_interface = true
            }
        };
        return JsonSerializer.Serialize(configuration, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
    }

    private static void ValidatePrefix(string value, AddressFamily? expectedFamily)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var parts = value.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var address) ||
            !int.TryParse(parts[1], out var length) ||
            (expectedFamily.HasValue && address.AddressFamily != expectedFamily) ||
            (address.AddressFamily != AddressFamily.InterNetwork && address.AddressFamily != AddressFamily.InterNetworkV6) ||
            length <= 0 ||
            length > (address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
        {
            throw new ArgumentException($"Invalid IP prefix: {value}");
        }
    }
}
