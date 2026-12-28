using Proxy.Core;

namespace Proxy.Core.Tests;

public sealed class WindowsNetworkSnapshotTests
{
    [Fact]
    public void DoesNotPollAnOccupiedInterfaceName()
    {
        var checks = 0;
        Assert.Throws<InvalidOperationException>(() =>
            WindowsNetworkSnapshot.EnsureTunnelNameAvailable(() => { checks++; return true; }));
        Assert.Equal(1, checks);
    }

    [Fact]
    public void AcceptsAnUnusedInterfaceName()
    {
        WindowsNetworkSnapshot.EnsureTunnelNameAvailable(() => false);
    }

    [Theory]
    [InlineData("Proxy Tunnel", true)]
    [InlineData("proxy tunnel 11223344556677889900aabbccddeeff", true)]
    [InlineData("Proxy Tunnel other VPN", false)]
    [InlineData("Proxy Tunnel 11223344-5566-7788-9900-aabbccddeeff", false)]
    [InlineData("Ethernet", false)]
    public void RecognizesOnlyTheApplicationTunnelNameFamily(string name, bool expected)
    {
        Assert.Equal(expected, TunnelInterfaceName.IsManaged(name));
    }
}
