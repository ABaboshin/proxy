using Proxy.Core;

namespace Proxy.Core.Tests;

public class ThroughputMonitorTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static ThroughputMonitor WithBaseline()
    {
        var monitor = new ThroughputMonitor();
        for (var i = 0; i < 3; i++)
            monitor.Observe(1024 * 1024 * 5, Interval);
        return monitor;
    }

    [Fact]
    public void ReportsSustainedLowActiveThroughputAndRecovers()
    {
        var monitor = WithBaseline();
        for (var i = 0; i < 5; i++)
            Assert.Equal(ThroughputState.Normal, monitor.Observe(50 * 1024 * 5, Interval));

        Assert.Equal(ThroughputState.PossiblySlow, monitor.Observe(50 * 1024 * 5, Interval));
        Assert.Equal(ThroughputState.PossiblySlow, monitor.Observe(1024 * 1024 * 5, Interval));
        Assert.Equal(ThroughputState.PossiblySlow, monitor.Observe(1024 * 1024 * 5, Interval));
        Assert.Equal(ThroughputState.Normal, monitor.Observe(1024 * 1024 * 5, Interval));
    }

    [Fact]
    public void IdleTrafficDoesNotCauseASlowWarning()
    {
        var monitor = WithBaseline();
        for (var i = 0; i < 20; i++)
            Assert.Equal(ThroughputState.Idle, monitor.Observe(0, Interval));
    }

    [Fact]
    public void DoesNotInferSlowdownWithoutAnActiveBaseline()
    {
        var monitor = new ThroughputMonitor();
        for (var i = 0; i < 20; i++)
            Assert.Equal(ThroughputState.Learning, monitor.Observe(10 * 1024 * 5, Interval));
    }

    [Fact]
    public void AnIdleIntervalInterruptsASlowSequence()
    {
        var monitor = WithBaseline();
        for (var i = 0; i < 5; i++)
            monitor.Observe(50 * 1024 * 5, Interval);

        Assert.Equal(ThroughputState.Idle, monitor.Observe(0, Interval));
        Assert.Equal(ThroughputState.Normal, monitor.Observe(50 * 1024 * 5, Interval));
    }

    [Fact]
    public void ForgetsAnOutdatedBaselineAfterExtendedInactivity()
    {
        var monitor = WithBaseline();
        for (var i = 0; i < 60; i++)
            monitor.Observe(0, Interval);

        Assert.Equal(ThroughputState.Learning, monitor.Observe(50 * 1024 * 5, Interval));
    }

    [Theory]
    [InlineData(-1, 5)]
    [InlineData(0, 0)]
    [InlineData(0, 31)]
    public void RejectsInvalidSamples(long bytes, int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ThroughputMonitor().Observe(bytes, TimeSpan.FromSeconds(seconds)));
}
