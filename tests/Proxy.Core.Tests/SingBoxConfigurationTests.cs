using System.Net;
using System.Text.Json;
using Proxy.Core;

namespace Proxy.Core.Tests;

public class SingBoxConfigurationTests
{
    private static SingBoxConfiguration Configuration() => new(
        "ProxyTun", "172.29.0.1/30", "fd00:1234:5678::1/126",
        IPAddress.Parse("203.0.113.1"), ["192.168.10.0/24", "fe80::/64"],
        12345, Guid.Parse("aabbccdd-1122-3344-5566-778899aabbcc"), IPAddress.Parse("1.1.1.1"));

    [Fact]
    public void RoutesDnsDirectlyAndBothIpFamiliesThroughTheRelay()
    {
        using var document = JsonDocument.Parse(Configuration().ToJson());
        var root = document.RootElement;
        var inbound = root.GetProperty("inbounds")[0];
        var outbound = root.GetProperty("outbounds")[0];
        var dns = root.GetProperty("dns").GetProperty("servers")[0];

        Assert.True(inbound.GetProperty("auto_route").GetBoolean());
        Assert.True(inbound.GetProperty("strict_route").GetBoolean());
        Assert.Equal(2, inbound.GetProperty("address").GetArrayLength());
        Assert.Equal("native", inbound.GetProperty("dns_mode").GetString());
        Assert.Equal("1.1.1.1", dns.GetProperty("server").GetString());
        Assert.False(dns.TryGetProperty("detour", out _));
        Assert.Equal("direct-dns", root.GetProperty("dns").GetProperty("final").GetString());
        Assert.False(root.GetProperty("dns").TryGetProperty("rules", out _));
        Assert.Equal(1, root.GetProperty("route").GetProperty("rules").GetArrayLength());
        Assert.Equal("ssh-relay", root.GetProperty("route").GetProperty("final").GetString());
        Assert.True(root.GetProperty("route").GetProperty("auto_detect_interface").GetBoolean());
        Assert.Equal("hijack-dns", root.GetProperty("route").GetProperty("rules")[0].GetProperty("action").GetString());
        Assert.Equal("127.0.0.1", outbound.GetProperty("server").GetString());
        Assert.Equal(12345, outbound.GetProperty("server_port").GetInt32());
        Assert.Equal("xudp", outbound.GetProperty("packet_encoding").GetString());
        Assert.False(outbound.TryGetProperty("network", out _));
    }

    [Fact]
    public void Ipv4OnlySuppressesAaaaAndRejectsIpv6AfterDnsInterception()
    {
        using var document = JsonDocument.Parse((Configuration() with { Ipv4Only = true }).ToJson());
        var root = document.RootElement;
        var dns = root.GetProperty("dns");
        var dnsRule = dns.GetProperty("rules")[0];
        Assert.Equal("AAAA", dnsRule.GetProperty("query_type")[0].GetString());
        Assert.Equal("predefined", dnsRule.GetProperty("action").GetString());
        Assert.Equal("NOERROR", dnsRule.GetProperty("rcode").GetString());
        Assert.Equal("1.1.1.1", dns.GetProperty("servers")[0].GetProperty("server").GetString());
        Assert.False(dns.GetProperty("servers")[0].TryGetProperty("detour", out _));

        var rules = root.GetProperty("route").GetProperty("rules");
        Assert.Equal(2, rules.GetArrayLength());
        Assert.Equal("hijack-dns", rules[0].GetProperty("action").GetString());
        Assert.Equal(6, rules[1].GetProperty("ip_version").GetInt32());
        Assert.Equal("reject", rules[1].GetProperty("action").GetString());
        Assert.True(rules[1].GetProperty("no_drop").GetBoolean());
        Assert.Equal("ssh-relay", root.GetProperty("route").GetProperty("final").GetString());
        Assert.Equal(2, root.GetProperty("inbounds")[0].GetProperty("address").GetArrayLength());
    }

    [Fact]
    public void ExcludesOnlySpecifiedLocalNetworksAndSshHost()
    {
        using var document = JsonDocument.Parse(Configuration().ToJson());
        var exclusions = document.RootElement.GetProperty("inbounds")[0]
            .GetProperty("route_exclude_address").EnumerateArray().Select(e => e.GetString()).ToArray();

        Assert.Equal(["192.168.10.0/24", "fe80::/64", "203.0.113.1/32"], exclusions);
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("invalid")]
    [InlineData("10.0.0.0/33")]
    public void RejectsInvalidOrDefaultRouteExclusions(string prefix)
    {
        Assert.Throws<ArgumentException>(() => (Configuration() with { LocalNetworkPrefixes = [prefix] }).ToJson());
    }

    [Fact]
    public void RejectsEmptyRelayUserId() =>
        Assert.Throws<ArgumentException>(() => (Configuration() with { RelayUserId = Guid.Empty }).ToJson());

    [Fact]
    public void RejectsWrongTunAddressFamily() =>
        Assert.Throws<ArgumentException>(() => (Configuration() with { Ipv4Address = "fd00::1/64" }).ToJson());

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:1.1.1.1")]
    public void RejectsInvalidDirectDnsAddress(string address) =>
        Assert.Throws<ArgumentException>(() => (Configuration() with { DnsServer = IPAddress.Parse(address) }).ToJson());
}
