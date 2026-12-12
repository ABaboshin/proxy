using Proxy.Core;

namespace Proxy.Service;

internal sealed class TrafficSampler
{
    private ThroughputMonitor _monitor = new();
    private (long Received, long Sent)? _previous;

    internal ThroughputState Observe((long Received, long Sent) current, TimeSpan elapsed)
    {
        if (current.Received < 0 || current.Sent < 0)
            throw new InvalidOperationException("The tunnel counters are invalid.");
        var previous = _previous;
        _previous = current;
        if (previous is null || current.Received < previous.Value.Received || current.Sent < previous.Value.Sent ||
            elapsed <= TimeSpan.Zero || elapsed > TimeSpan.FromSeconds(30))
        {
            _monitor = new ThroughputMonitor();
            return ThroughputState.Learning;
        }
        var transferred = checked(current.Received - previous.Value.Received + current.Sent - previous.Value.Sent);
        return _monitor.Observe(transferred, elapsed);
    }

    internal void Reset()
    {
        _previous = null;
        _monitor = new ThroughputMonitor();
    }
}
