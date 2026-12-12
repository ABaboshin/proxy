using System.Diagnostics;
using Proxy.Core;

namespace Proxy.Core.Tests;

public sealed class WindowsNetworkSnapshotTests
{
    [Fact]
    public async Task WaitsForThePreviousTunnelNameToBeReleased()
    {
        var checks = 0;
        await WindowsNetworkSnapshot.WaitForTunnelNameAvailableAsync(
            () => ++checks < 3, TimeSpan.FromSeconds(1), TimeSpan.Zero, CancellationToken.None);
        Assert.Equal(3, checks);
    }

    [Fact]
    public async Task RefusesAnInterfaceThatRemainsInUse()
    {
        var started = Stopwatch.GetTimestamp();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WindowsNetworkSnapshot.WaitForTunnelNameAvailableAsync(
                () => true, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(10), CancellationToken.None));
        Assert.Contains("already in use", error.Message);
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task WaitingCanBeCanceled()
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = WindowsNetworkSnapshot.WaitForTunnelNameAvailableAsync(
            () => true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }
}
