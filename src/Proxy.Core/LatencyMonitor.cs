namespace Proxy.Core;

public enum LatencyState
{
    WarmingUp,
    Normal,
    Slow
}

public sealed class LatencyMonitor
{
    private const int MinimumBaselineSamples = 5;
    private const int MaximumBaselineSamples = 20;
    private const int ConsecutiveSamplesForChange = 3;
    private static readonly TimeSpan AbsoluteSlowThreshold = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RelativeSlowMinimum = TimeSpan.FromMilliseconds(500);
    private readonly Queue<TimeSpan> _baseline = new();
    private int _slowCount;
    private int _normalCount;
    private bool _slow;

    public LatencyState Observe(TimeSpan latency)
    {
        if (latency <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(latency));

        var relativeSlow = _baseline.Count >= MinimumBaselineSamples &&
            latency >= RelativeSlowMinimum &&
            latency.TotalMilliseconds >= MedianMilliseconds() * 3;
        var sampleSlow = latency >= AbsoluteSlowThreshold || relativeSlow;

        if (sampleSlow)
        {
            _normalCount = 0;
            _slowCount++;
            if (_slowCount >= ConsecutiveSamplesForChange)
                _slow = true;
        }
        else
        {
            _slowCount = 0;
            _normalCount++;
            if (_normalCount >= ConsecutiveSamplesForChange)
                _slow = false;
            _baseline.Enqueue(latency);
            if (_baseline.Count > MaximumBaselineSamples)
                _baseline.Dequeue();
        }

        if (_slow)
            return LatencyState.Slow;
        return _baseline.Count < MinimumBaselineSamples ? LatencyState.WarmingUp : LatencyState.Normal;
    }

    private double MedianMilliseconds()
    {
        var samples = _baseline.Select(sample => sample.TotalMilliseconds).Order().ToArray();
        var middle = samples.Length / 2;
        return samples.Length % 2 == 0
            ? (samples[middle - 1] + samples[middle]) / 2
            : samples[middle];
    }
}
