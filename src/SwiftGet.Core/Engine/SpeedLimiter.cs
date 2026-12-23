namespace SwiftGet.Core.Engine;

/// <summary>
/// A token bucket shared by any number of connections. Each caller reports bytes it has just received
/// and waits as long as it takes for the bucket to pay for them, so the total rate stays at <see cref="Rate"/>.
/// </summary>
public sealed class SpeedLimiter(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private long _rate;
    private double _tokens;
    private long _last;

    /// <summary>Bytes per second; 0 or less = unlimited. Can be changed while downloads run.</summary>
    public long Rate
    {
        get { lock (_lock) return _rate; }
        set
        {
            lock (_lock)
            {
                _rate = Math.Max(0, value);
                _tokens = 0;
                _last = _time.GetTimestamp();
            }
        }
    }

    /// <summary>How long the caller must wait to stay under the rate after receiving <paramref name="bytes"/>.</summary>
    public TimeSpan Reserve(int bytes)
    {
        lock (_lock)
        {
            if (_rate <= 0) return TimeSpan.Zero;
            var now = _time.GetTimestamp();
            var elapsed = _time.GetElapsedTime(_last, now).TotalSeconds;
            _last = now;
            // At most half a second of credit builds up while idle, so a burst cannot exceed the rate by much.
            _tokens = Math.Min(_tokens + elapsed * _rate, _rate * 0.5);
            _tokens -= bytes;
            return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _rate);
        }
    }

    public async ValueTask ConsumeAsync(int bytes, CancellationToken ct)
    {
        var wait = Reserve(bytes);
        if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct).ConfigureAwait(false);
    }
}
