using QaaS.Framework.Protocols.ConfigurationObjects.Packet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Tracks one sender's frame budget and earliest legal dispatch across chunks and iterations.</summary>
/// <remarks>Durations use monotonic time. The first upload is outside the budget. Subsequent uploads and
/// policy delays count toward both the configured pause and the rate interval.</remarks>
internal sealed class PacketReplaySchedule(PacketSenderConfig configuration)
{
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private long? _firstDispatch;
    private TimeSpan _nextDispatch;
    private long _sent;
    private bool _finished;
    internal TimeSpan Elapsed =>
        _firstDispatch is { } start ? Clock.GetElapsedTime(start) : TimeSpan.Zero;
    internal TimeSpan Remaining =>
        configuration.ReplayDurationSeconds is { } seconds
            ? TimeSpan.FromSeconds(seconds) - Elapsed
            : TimeSpan.MaxValue;

    internal long? RemainingItems =>
        _finished || Remaining <= TimeSpan.Zero ? 0 : GetReplayLimit(configuration) - _sent;

    internal TimeSpan NextBurstDelay =>
        (_nextDispatch - Elapsed) is { Ticks: > 0 } delay ? delay : TimeSpan.Zero;

    /// <summary>Combines the frame cap with the fixed-rate upper bound for a timed replay.</summary>
    internal static long? GetReplayLimit(PacketSenderConfig config)
    {
        if (
            config.ReplayDurationSeconds is not { } seconds
            || config.ReplayRatePacketsPerSecond is not { } rate
        )
            return config.ReplayPacketCount;
        var timed = (long)seconds * rate;
        return config.ReplayPacketCount is { } count ? Math.Min(count, timed) : timed;
    }

    internal bool Started => _firstDispatch.HasValue;

    /// <summary>Resets the budget when a new connection replaces the previous run.</summary>
    internal void Reset()
    {
        _firstDispatch = null;
        _nextDispatch = TimeSpan.Zero;
        _finished = false;
        _sent = 0;
    }

    /// <summary>Checks count and time before staging, and again immediately before dispatch.</summary>
    internal bool CanDispatch => RemainingItems != 0 && NextBurstDelay < Remaining;

    /// <summary>Waits only for the portion of the interval left after staging and action policies.</summary>
    internal void WaitForNextBurst(CancellationToken token)
    {
        while (CanDispatch && NextBurstDelay is { Ticks: > 0 } delay)
        {
            token.WaitHandle.WaitOne(
                (int)Math.Min(int.MaxValue, Math.Ceiling(delay.TotalMilliseconds))
            );
            token.ThrowIfCancellationRequested();
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Chooses a prefix which can start within the current duration budget.</summary>
    internal (int Limit, TimeSpan Expected) SelectBurst(
        int frameCount,
        List<TimeSpan>? replayOffsets,
        TimeSpan remaining
    )
    {
        if (configuration.ReplayRatePacketsPerSecond is { } rate)
        {
            var count = (int)Math.Min(frameCount, Math.Ceiling(remaining.TotalSeconds * rate));
            return (count, Interval(count, rate));
        }

        var offsets = replayOffsets!;
        var limit = offsets.FindIndex(offset => offset >= remaining);
        if (limit < 0)
            limit = frameCount;
        return (limit, offsets[limit - 1]);
    }

    /// <summary>Starts the replay timer at the first dispatch, after the staged file was acknowledged.</summary>
    internal TimeSpan Dispatch()
    {
        _firstDispatch ??= Clock.GetTimestamp();
        return Elapsed;
    }

    /// <summary>Schedules the next burst only after the remote counters have been verified.</summary>
    internal void Confirm(TimeSpan dispatch, TimeSpan confirmation, int count, bool cutoff)
    {
        _sent += count;
        _nextDispatch = NextDispatch(dispatch, confirmation, count);
        _finished =
            cutoff
            || (
                configuration.ReplayDurationSeconds is { } seconds
                && _nextDispatch >= TimeSpan.FromSeconds(seconds)
            );
    }

    /// <summary>Overlaps the pause with rate pacing. A delayed remote start still leaves one full interval after confirmation.</summary>
    private TimeSpan NextDispatch(TimeSpan dispatch, TimeSpan confirmation, int count)
    {
        var pause = TimeSpan.FromMilliseconds(configuration.BurstPauseMs);
        if (configuration.ReplayRatePacketsPerSecond is not { } rate)
            return confirmation + pause;
        var interval = Interval(1, rate);
        var afterConfirmation = confirmation + (pause > interval ? pause : interval);
        var afterDispatch = dispatch + Interval(count, rate);
        return afterDispatch > afterConfirmation ? afterDispatch : afterConfirmation;
    }

    private static TimeSpan Interval(int frames, int rate) =>
        TimeSpan.FromTicks(((long)frames * TimeSpan.TicksPerSecond + rate - 1) / rate);
}
