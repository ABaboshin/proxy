using Proxy.Core;
using Proxy.Service;

namespace Proxy.Core.Tests;

public class TrafficSamplerTests
{
    [Fact]
    public void DetectsSustainedDropUsingCounterDeltas()
    {
        var sampler = new TrafficSampler();
        long received = 0;
        var interval = TimeSpan.FromSeconds(5);
        Assert.Equal(ThroughputState.Learning, sampler.Observe((received, 0), interval));
        for (var i = 0; i < 3; i++)
            sampler.Observe((received += 5 * 1024 * 1024, 0), interval);
        ThroughputState result = default;
        for (var i = 0; i < 6; i++)
            result = sampler.Observe((received += 50 * 1024 * 5, 0), interval);
        Assert.Equal(ThroughputState.PossiblySlow, result);
    }

    [Fact]
    public void CounterResetOrLongGapDiscardsBaseline()
    {
        var sampler = new TrafficSampler();
        sampler.Observe((100, 100), TimeSpan.FromSeconds(5));
        Assert.Equal(ThroughputState.Learning, sampler.Observe((1, 1), TimeSpan.FromSeconds(5)));
        Assert.Equal(ThroughputState.Learning, sampler.Observe((10, 10), TimeSpan.FromSeconds(31)));
    }
}
