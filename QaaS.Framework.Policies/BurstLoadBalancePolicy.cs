using QaaS.Framework.Policies.Extentions.Stopwatch;
using Timer = QaaS.Framework.Policies.Extentions.Stopwatch.Timer;

namespace QaaS.Framework.Policies;

/// <summary>
/// Keeps a fixed schedule from the start of the chain. After a delay only the most
/// recent <c>MaxBurstSize</c> slots can still be used, including the current one.
/// </summary>
internal sealed class BurstLoadBalancePolicy : Policy
{
    private readonly object _gate = new();
    private readonly IHighResolutionTimer _clock;
    private readonly double _periodMs;
    private readonly double _maxLagMs;
    private readonly bool _canSleepForShortDelays;
    private double _nextMs;

    internal BurstLoadBalancePolicy(double rate, ulong intervalMs, int maxBurstSize,
        IHighResolutionTimer? clock = null)
    {
        if (!double.IsFinite(rate) || rate < 1)
            throw new ArgumentOutOfRangeException(nameof(rate));
        ArgumentOutOfRangeException.ThrowIfZero(intervalMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBurstSize);

        _clock = clock ?? new Timer();
        _periodMs = intervalMs / rate;
        _maxLagMs = (maxBurstSize - 1) * _periodMs;
        // A one-millisecond wait can take a full scheduler tick. Only yield the
        // last fraction when the configured burst can absorb a coarse wakeup.
        _canSleepForShortDelays = _maxLagMs >= (OperatingSystem.IsWindows() ? 32 : 2);
    }

    protected override uint Index { get; set; } = int.MaxValue;

    protected override void SetupThis()
    {
        lock (_gate)
        {
            _clock.Restart();
            _nextMs = _periodMs;
        }
    }

    protected override void RunThis()
    {
        lock (_gate)
        {
            if (_nextMs == 0)
                SetupThis();

            var now = _clock.ElapsedTotalMilliseconds;
            while (now < _nextMs)
            {
                var remaining = _nextMs - now;
                if (remaining >= 1 || _canSleepForShortDelays)
                    Monitor.Wait(_gate, (int)Math.Clamp(remaining, 1, int.MaxValue));
                else
                    Thread.SpinWait(20);

                // A timed wait releases the lock. Another caller may have used
                // the slot, so check both the clock and the deadline again.
                now = _clock.ElapsedTotalMilliseconds;
            }

            _nextMs = Math.Max(_nextMs, now - _maxLagMs) + _periodMs;
        }
    }
}
