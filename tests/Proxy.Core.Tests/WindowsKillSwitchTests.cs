using System.Net;
using System.Runtime.InteropServices;
using Proxy.Core;

namespace Proxy.Core.Tests;

public class WindowsKillSwitchTests
{
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.10");
    private static readonly LocalNetwork Lan = new(IPNetwork.Parse("192.168.10.0/24"), 42);
    private static readonly LocalNetwork LanV6 = new(IPNetwork.Parse("fd01:1234::/64"), 42);

    [Fact]
    public void PolicyOnlyAllowsExpectedPathsAndBlocksDirectDns()
    {
        var rules = FirewallPolicy.Create(Server, 22, [Lan, LanV6], 99);

        Assert.True(Permitted(rules, FirewallLayer.ConnectV4, Server, 4, 6, 22, application: true));
        Assert.True(Permitted(rules, FirewallLayer.ConnectV4, Server, 4, 6, 22));
        Assert.False(Permitted(rules, FirewallLayer.TransportV4, Server, 4, 17, 22));
        Assert.False(Permitted(rules, FirewallLayer.TransportV4, Server, 4, 6, 443));
        Assert.True(Permitted(rules, FirewallLayer.ConnectV4, IPAddress.Parse("192.168.10.20"), 42, 6, 443));
        Assert.False(Permitted(rules, FirewallLayer.ConnectV4, IPAddress.Parse("192.168.10.20"), 77, 6, 443));
        Assert.False(Permitted(rules, FirewallLayer.ConnectV4, IPAddress.Parse("192.168.10.1"), 42, 17, 53));
        Assert.False(Permitted(rules, FirewallLayer.TransportV4, IPAddress.Parse("192.168.10.1"), 42, 6, 53));
        Assert.True(Permitted(rules, FirewallLayer.ConnectV6, IPAddress.Parse("fd01:1234::2"), 42, 6, 443));
        Assert.False(Permitted(rules, FirewallLayer.ConnectV6, IPAddress.Parse("2001:db8::1"), 42, 6, 443));
        Assert.True(Permitted(rules, FirewallLayer.PacketV6, IPAddress.Parse("ff02::1"), 42, 58, 0));
        Assert.False(Permitted(rules, FirewallLayer.PacketV6, IPAddress.Parse("ff05::1"), 42, 58, 0));
        Assert.True(Permitted(rules, FirewallLayer.TransportV4, IPAddress.Broadcast, 42, 17, 67));
        Assert.True(Permitted(rules, FirewallLayer.ConnectV6, IPAddress.Parse("2001:db8::1"), 99, 17, 53));
        Assert.True(Permitted(rules, FirewallLayer.PacketV4, IPAddress.Loopback, 1, 6, 80, loopback: true));
        Assert.False(Permitted(rules, FirewallLayer.ForwardV4, IPAddress.Parse("192.168.10.20"), 42, 6, 443));
        Assert.False(Permitted(rules, FirewallLayer.ForwardV6, IPAddress.Parse("fd01:1234::2"), 99, 6, 443));
    }

    [Fact]
    public void SshOnDnsPortIsAllowedOnlyForTheConfiguredApplication()
    {
        var rules = FirewallPolicy.Create(Server, 53, [Lan], null);
        Assert.True(Permitted(rules, FirewallLayer.ConnectV4, Server, 42, 6, 53, application: true));
        Assert.False(Permitted(rules, FirewallLayer.ConnectV4, Server, 42, 6, 53));
        Assert.False(Permitted(rules, FirewallLayer.ConnectV4, Server, 42, 17, 53, application: true));
        var active = FirewallPolicy.Create(Server, 53, [Lan], 99);
        Assert.True(Permitted(active, FirewallLayer.ConnectV4, Server, 42, 6, 53));
        Assert.False(Permitted(active, FirewallLayer.ConnectV4, Server, 42, 17, 53));
    }

    [Theory]
    [InlineData("203.0.113.10", "203.0.113.11", false)]
    [InlineData("2001:db8::10", "2001:db8::11", true)]
    public void ActiveTunnelAllowsAnyApplicationOnlyToConfiguredSshEndpoint(
        string host, string otherHost, bool ipv6)
    {
        var server = IPAddress.Parse(host);
        var connect = ipv6 ? FirewallLayer.ConnectV6 : FirewallLayer.ConnectV4;
        var transport = ipv6 ? FirewallLayer.TransportV6 : FirewallLayer.TransportV4;
        var active = FirewallPolicy.Create(server, 2222, [Lan, LanV6], 99);
        foreach (var layer in new[] { connect, transport })
        {
            Assert.True(Permitted(active, layer, server, 4, 6, 2222));
            Assert.False(Permitted(active, layer, server, 4, 6, 22));
            Assert.False(Permitted(active, layer, server, 4, 17, 2222));
            Assert.False(Permitted(active, layer, IPAddress.Parse(otherHost), 4, 6, 2222));
        }
        var inactive = FirewallPolicy.Create(server, 2222, [Lan, LanV6], null);
        Assert.False(Permitted(inactive, connect, server, 4, 6, 2222));
        Assert.True(Permitted(inactive, connect, server, 4, 6, 2222, application: true));
    }

    [Theory]
    [InlineData("1.1.1.1", "1.0.0.1", false)]
    [InlineData("2001:4860:4860::8888", "2001:4860:4860::8844", true)]
    public void DirectDnsExceptionIsRestrictedToResolverPortAndKnownInterfaces(
        string resolver, string other, bool ipv6)
    {
        var dns = IPAddress.Parse(resolver);
        var connect = ipv6 ? FirewallLayer.ConnectV6 : FirewallLayer.ConnectV4;
        var transport = ipv6 ? FirewallLayer.TransportV6 : FirewallLayer.TransportV4;
        var packet = ipv6 ? FirewallLayer.PacketV6 : FirewallLayer.PacketV4;
        var rules = FirewallPolicy.Create(Server, 22, [Lan, LanV6], 99, dns);
        foreach (var layer in new[] { connect, transport })
        {
            Assert.True(Permitted(rules, layer, dns, 42, 17, 53));
            Assert.True(Permitted(rules, layer, dns, 42, 6, 53));
            Assert.False(Permitted(rules, layer, dns, 77, 17, 53));
            Assert.False(Permitted(rules, layer, IPAddress.Parse(other), 42, 17, 53));
            Assert.False(Permitted(rules, layer, dns, 42, 6, 443));
        }
        Assert.True(Permitted(rules, packet, dns, 42, 17, 53));
        Assert.False(Permitted(rules, packet, dns, 77, 17, 53));
        Assert.Throws<ArgumentException>(() => FirewallPolicy.Create(Server, 22, [Lan, LanV6], null, dns));
    }

    [Fact]
    public void SwitchRemainsArmedUntilRoutingStopsAndExplicitDispose()
    {
        var backend = new FakeBackend();
        using var killSwitch = WindowsKillSwitch.CreateForTest(Server, 22, "proxy-tun", backend, _ => [Lan]);
        var config = Configuration();
        killSwitch.BeginRouting(Server, 22, config);
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, Server, 4, 6, 22));
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, config.DnsServer, 42, 17, 53));
        Assert.Throws<InvalidOperationException>(killSwitch.Dispose);
        killSwitch.AllowTunnel(config);
        Assert.True(Permitted(backend.Rules, FirewallLayer.ConnectV4, Server, 4, 6, 22));
        Assert.True(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("8.8.8.8"), 99, 6, 443));
        Assert.True(Permitted(backend.Rules, FirewallLayer.ConnectV4, config.DnsServer, 42, 17, 53));
        killSwitch.RefreshNetworks();
        Assert.True(Permitted(backend.Rules, FirewallLayer.ConnectV4, config.DnsServer, 42, 17, 53));
        killSwitch.EndRouting();
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, Server, 4, 6, 22));
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("8.8.8.8"), 99, 6, 443));
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, config.DnsServer, 42, 17, 53));
        Assert.False(backend.Disposed);
        killSwitch.Dispose();
        Assert.True(backend.Disposed);
    }

    [Fact]
    public async Task NetworkRefreshFailureDropsLanAndTunnelAndReportsError()
    {
        var backend = new FakeBackend();
        var failCapture = false;
        using var killSwitch = WindowsKillSwitch.CreateForTest(Server, 22, "proxy-tun", backend, _ =>
            failCapture ? throw new InvalidOperationException("snapshot failed") : [Lan]);
        killSwitch.BeginRouting(Server, 22, Configuration());
        killSwitch.AllowTunnel(Configuration());
        failCapture = true;
        killSwitch.RefreshNetworks();

        Assert.Equal("snapshot failed", (await killSwitch.Failure).Message);
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("192.168.10.20"), 42, 6, 443));
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("8.8.8.8"), 99, 6, 443));
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, Server, 4, 6, 22));
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, Configuration().DnsServer, 42, 17, 53));
        killSwitch.EndRouting();
    }

    [Fact]
    public void NetworkRefreshReplacesRatherThanRetainsOldLan()
    {
        var networks = new[] { Lan };
        var backend = new FakeBackend();
        using var killSwitch = WindowsKillSwitch.CreateForTest(Server, 22, "proxy-tun", backend, _ => networks);
        networks = [new LocalNetwork(IPNetwork.Parse("192.168.11.0/24"), 42)];
        killSwitch.RefreshNetworks();
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("192.168.10.2"), 42, 6, 443));
        Assert.True(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("192.168.11.2"), 42, 6, 443));
    }

    [Fact]
    public async Task FailedTunnelRemovalKeepsSwitchArmedAndReportsFailure()
    {
        var backend = new FakeBackend();
        using var killSwitch = WindowsKillSwitch.CreateForTest(Server, 22, "proxy-tun", backend, _ => [Lan]);
        killSwitch.BeginRouting(Server, 22, Configuration());
        killSwitch.AllowTunnel(Configuration());
        backend.FailNext = true;
        Assert.Throws<InvalidOperationException>(killSwitch.EndRouting);
        Assert.Equal("update failed", (await killSwitch.Failure).Message);
        Assert.Throws<InvalidOperationException>(killSwitch.Dispose);
        killSwitch.EndRouting();
    }

    [Fact]
    public async Task ChangedTunnelIdentityFailsClosed()
    {
        var backend = new FakeBackend();
        ulong tunnelLuid = 99;
        using var killSwitch = WindowsKillSwitch.CreateForTest(Server, 22, "proxy-tun", backend,
            _ => [Lan], (_, _, _) => tunnelLuid);
        killSwitch.BeginRouting(Server, 22, Configuration());
        killSwitch.AllowTunnel(Configuration());
        tunnelLuid = 100;
        killSwitch.RefreshNetworks();
        Assert.Contains("identity changed", (await killSwitch.Failure).Message);
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("8.8.8.8"), 99, 6, 443));
        Assert.False(Permitted(backend.Rules, FirewallLayer.ConnectV4, IPAddress.Parse("192.168.10.20"), 42, 6, 443));
        killSwitch.EndRouting();
    }

    [Fact]
    public void RoutingRejectsMismatchedServerAndLan()
    {
        var backend = new FakeBackend();
        using var killSwitch = WindowsKillSwitch.CreateForTest(Server, 22, "proxy-tun", backend, _ => [Lan]);
        Assert.Throws<InvalidOperationException>(() => killSwitch.BeginRouting(Server, 23, Configuration()));
        Assert.Throws<InvalidOperationException>(() => killSwitch.BeginRouting(Server, 22, Configuration() with { LocalNetworkPrefixes = ["10.0.0.0/8"] }));
    }

    [Fact]
    public void NativeStructuresMatchWindowsSdkX64Layout()
    {
        if (!Environment.Is64BitProcess)
            return;
        Assert.Equal(72, Marshal.SizeOf<WindowsFirewallBackend.Native.Session>());
        Assert.Equal(72, Marshal.SizeOf<WindowsFirewallBackend.Native.Sublayer>());
        Assert.Equal(200, Marshal.SizeOf<WindowsFirewallBackend.Native.Filter>());
        Assert.Equal(40, Marshal.SizeOf<WindowsFirewallBackend.Native.FilterCondition>());
        Assert.Equal(16, Marshal.SizeOf<WindowsFirewallBackend.Native.Value>());
        Assert.Equal(32, Marshal.OffsetOf<WindowsFirewallBackend.Native.Session>("Flags").ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<WindowsFirewallBackend.Native.Sublayer>("Weight").ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<WindowsFirewallBackend.Native.FilterCondition>("Value").ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<WindowsFirewallBackend.Native.Value>("Data").ToInt32());
        Assert.Equal(120, Marshal.OffsetOf<WindowsFirewallBackend.Native.Filter>("Conditions").ToInt32());
        Assert.Equal(128, Marshal.OffsetOf<WindowsFirewallBackend.Native.Filter>("Action").ToInt32());
        Assert.Equal(152, Marshal.OffsetOf<WindowsFirewallBackend.Native.Filter>("Context").ToInt32());
        Assert.Equal(184, Marshal.OffsetOf<WindowsFirewallBackend.Native.Filter>("EffectiveWeight").ToInt32());
    }

    private static SingBoxConfiguration Configuration() => new(
        "proxy-tun", "172.29.0.1/30", "fd00:1234::1/126", Server,
        ["192.168.10.0/24"], 1234, Guid.NewGuid(), IPAddress.Parse("1.1.1.1"));

    private static bool Permitted(IReadOnlyList<FirewallRule> rules, FirewallLayer layer, IPAddress remote,
        ulong luid, byte protocol, ushort port, bool application = false, bool loopback = false)
    {
        return rules.Where(x => x.Layer == layer && x.Conditions.All(condition => condition switch
            {
                LoopbackCondition => loopback,
                InterfaceCondition item => item.Luid == luid,
                RemoteNetworkCondition item => item.Network.Contains(remote),
                ApplicationCondition => application,
                ProtocolCondition item => item.Protocol == protocol,
                RemotePortCondition item => item.Port == port,
                _ => throw new InvalidOperationException("Unexpected rule condition.")
            }))
            .OrderByDescending(x => x.Weight)
            .First().Permit;
    }

    private sealed class FakeBackend : IFirewallBackend
    {
        public IReadOnlyList<FirewallRule> Rules { get; private set; } = [];
        public bool Disposed { get; private set; }
        public bool FailNext { get; set; }
        public void Replace(IReadOnlyList<FirewallRule> rules)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("update failed");
            }
            Rules = rules;
        }
        public void Dispose() => Disposed = true;
    }
}
