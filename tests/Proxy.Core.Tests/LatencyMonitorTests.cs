using Proxy.Core;

namespace Proxy.Core.Tests;

public class LatencyMonitorTests
{
    [Fact]
    public void RequiresSustainedRelativeSlowdownAndSustainedRecovery()
    {
        var monitor = new LatencyMonitor();
        for (var i = 0; i < 5; i++)
            monitor.Observe(TimeSpan.FromMilliseconds(200));

        Assert.Equal(LatencyState.Normal, monitor.Observe(TimeSpan.FromMilliseconds(600)));
        Assert.Equal(LatencyState.Normal, monitor.Observe(TimeSpan.FromMilliseconds(600)));
        Assert.Equal(LatencyState.Slow, monitor.Observe(TimeSpan.FromMilliseconds(600)));
        Assert.Equal(LatencyState.Slow, monitor.Observe(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(LatencyState.Slow, monitor.Observe(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(LatencyState.Normal, monitor.Observe(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public void ReportsSustainedHighLatencyEvenWithoutABaseline()
    {
        var monitor = new LatencyMonitor();
        Assert.Equal(LatencyState.WarmingUp, monitor.Observe(TimeSpan.FromMilliseconds(1500)));
        Assert.Equal(LatencyState.WarmingUp, monitor.Observe(TimeSpan.FromMilliseconds(1500)));
        Assert.Equal(LatencyState.Slow, monitor.Observe(TimeSpan.FromMilliseconds(1500)));
    }

    [Fact]
    public void ABriefSpikeDoesNotTriggerAnAlert()
    {
        var monitor = new LatencyMonitor();
        for (var i = 0; i < 5; i++)
            monitor.Observe(TimeSpan.FromMilliseconds(100));

        monitor.Observe(TimeSpan.FromSeconds(2));
        monitor.Observe(TimeSpan.FromSeconds(2));
        Assert.Equal(LatencyState.Normal, monitor.Observe(TimeSpan.FromMilliseconds(100)));
        Assert.Equal(LatencyState.Normal, monitor.Observe(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void RejectsInvalidLatency() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyMonitor().Observe(TimeSpan.Zero));
}
