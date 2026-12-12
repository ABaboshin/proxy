namespace Proxy.Core;

public enum ThroughputState
{
    Idle,
    Learning,
    Normal,
    PossiblySlow,
    Unavailable
}

public sealed class ThroughputMonitor
{
    private const double MinimumActiveBytesPerSecond = 4 * 1024;
    private const double MinimumBaselineBytesPerSecond = 128 * 1024;
    private const int MinimumBaselineSamples = 3;
    private const int MaximumBaselineSamples = 20;
    private static readonly TimeSpan SlowDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RecoveryDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BaselineIdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumSampleDuration = TimeSpan.FromSeconds(30);

    private readonly Queue<double> _baseline = new();
    private TimeSpan _slowDuration;
    private TimeSpan _recoveryDuration;
    private TimeSpan _idleDuration;
    private bool _slow;

    public ThroughputState Observe(long bytesTransferred, TimeSpan duration)
    {
        if (bytesTransferred < 0)
            throw new ArgumentOutOfRangeException(nameof(bytesTransferred));
        if (duration <= TimeSpan.Zero || duration > MaximumSampleDuration)
            throw new ArgumentOutOfRangeException(nameof(duration));

        var bytesPerSecond = bytesTransferred / duration.TotalSeconds;
        if (bytesPerSecond < MinimumActiveBytesPerSecond)
        {
            _idleDuration = _idleDuration < BaselineIdleTimeout
                ? _idleDuration + duration : BaselineIdleTimeout;
            if (_idleDuration >= BaselineIdleTimeout)
                _baseline.Clear();
            _slowDuration = TimeSpan.Zero;
            _recoveryDuration = TimeSpan.Zero;
            _slow = false;
            return ThroughputState.Idle;
        }

        _idleDuration = TimeSpan.Zero;
        var sampleSlow = _baseline.Count >= MinimumBaselineSamples &&
            bytesPerSecond < MedianBaseline() / 4;

        if (sampleSlow)
        {
            _recoveryDuration = TimeSpan.Zero;
            if (_slowDuration < SlowDuration)
                _slowDuration += duration;
            if (_slowDuration >= SlowDuration)
                _slow = true;
        }
        else
        {
            _slowDuration = TimeSpan.Zero;
            if (_recoveryDuration < RecoveryDuration)
                _recoveryDuration += duration;
            if (_recoveryDuration >= RecoveryDuration)
                _slow = false;
            if (bytesPerSecond >= MinimumBaselineBytesPerSecond)
            {
                _baseline.Enqueue(bytesPerSecond);
                if (_baseline.Count > MaximumBaselineSamples)
                    _baseline.Dequeue();
            }
        }

        if (_slow)
            return ThroughputState.PossiblySlow;
        return _baseline.Count < MinimumBaselineSamples ? ThroughputState.Learning : ThroughputState.Normal;
    }

    private double MedianBaseline()
    {
        var samples = _baseline.Order().ToArray();
        var middle = samples.Length / 2;
        return samples.Length % 2 == 0
            ? (samples[middle - 1] + samples[middle]) / 2
            : samples[middle];
    }
}
