using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Utils.PacketUtils;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols;

/// <summary>Stages and replays packet bursts with tcpreplay over SSH.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public sealed class PacketSenderProtocol(PacketSenderConfig configuration, ILogger logger)
    : IChunkSender,
        IDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private SshClient? _client;
    private long? _firstDispatch;
    private TimeSpan _nextDispatch;
    private long _sent;
    private bool _finished;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    private TimeSpan SetupTimeout => TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);

    private TimeSpan Elapsed =>
        _firstDispatch is { } start ? Clock.GetElapsedTime(start) : TimeSpan.Zero;
    private TimeSpan RemainingDuration =>
        configuration.ReplayDurationSeconds is { } seconds
            ? TimeSpan.FromSeconds(seconds) - Elapsed
            : TimeSpan.MaxValue;

    /// <summary>Applies the smaller of the configured count and the timed fixed-rate limit across all chunks.</summary>
    internal long? RemainingItems
    {
        get
        {
            if (_finished || RemainingDuration <= TimeSpan.Zero)
                return 0;

            long? limit = configuration.ReplayPacketCount;
            if (
                configuration.ReplayDurationSeconds is { } seconds
                && configuration.ReplayRatePacketsPerSecond is { } rate
            )
            {
                var timed = (long)seconds * rate;
                limit = Math.Min(limit ?? timed, timed);
            }
            return limit - _sent;
        }
    }

    /// <summary>Subtracts time already spent on action policies and staging from the next wait.</summary>
    internal TimeSpan NextBurstDelay =>
        (_nextDispatch - Elapsed) is { Ticks: > 0 } delay ? delay : TimeSpan.Zero;

    private bool CanDispatch => RemainingItems != 0 && NextBurstDelay < RemainingDuration;

    /// <summary>Returns null because frames remain binary.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public SerializationType? GetSerializationType() => null;

    /// <summary>Starts the packet sender on its own SSH channel.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect()
    {
        if (_client != null)
            throw new InvalidOperationException("Packet sender already connected.");
        _client = PacketConnection.Connect(configuration);
        _firstDispatch = null;
        _nextDispatch = TimeSpan.Zero;
        _sent = 0;
        _finished = false;
    }

    /// <summary>Replays a chunk using the normal one-confirmation-per-item publisher contract.</summary>
    /// <remarks>Limit exact input with FromPcap.Count. A transport cutoff leaves the chunk incomplete
    /// and the Runner reports the count mismatch as an action failure.</remarks>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend) =>
        SendChunk(chunkDataToSend, CancellationToken.None);

    /// <summary>Stages a complete Ethernet burst and returns only confirmed transmissions.</summary>
    /// <param name="chunkDataToSend">Ordered raw frames. Metadata, when present, must describe complete Ethernet frames.</param>
    /// <param name="cancellationToken">Cancels the wait for the sender or interrupts this burst during staging, pacing or execution.</param>
    /// <remarks>A tool failure or ambiguous counter report fails the action. A confirmed cutoff may return a prefix.</remarks>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IReadOnlyList<DetailedData<object>> SendChunk(
        IEnumerable<Data<object>> chunkDataToSend,
        CancellationToken cancellationToken
    )
    {
        var client = _client
            ?? throw new InvalidOperationException("Packet sender is not connected.");
        return SendBurst(chunkDataToSend, cancellationToken, tool => new PacketCommand(
            client,
            tool,
            logger,
            cancellationToken
        ));
    }

    /// <summary>Shares one replay schedule across publisher workers. Use sequential publishing to preserve source order.</summary>
    internal IReadOnlyList<DetailedData<object>> SendBurst(
        IEnumerable<Data<object>> source,
        CancellationToken token,
        Func<PacketToolCommand, IPacketCommand> start
    )
    {
        _sendLock.Wait(token);
        try
        {
            return ReplayBurst(source, token, start);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Caps enumeration, stages the burst, then credits setup time against the next dispatch.</summary>
    private IReadOnlyList<DetailedData<object>> ReplayBurst(
        IEnumerable<Data<object>> source,
        CancellationToken token,
        Func<PacketToolCommand, IPacketCommand> start
    )
    {
        token.ThrowIfCancellationRequested();
        if (!CanDispatch)
            return [];
        if (RemainingItems is { } remaining && remaining < int.MaxValue)
            source = source.Take((int)remaining);
        var data = source.ToList();
        if (data.Count == 0)
            return [];
        if (
            data.Any(item =>
                item.Body is not byte[] { Length: >= PacketHeaders.EthernetHeaderSize }
            )
        )
            throw new InvalidDataException(
                "Packet replay requires at least a complete 14-byte Ethernet header."
            );

        using var pcap = new MemoryStream();
        var offsets =
            configuration.ReplayRatePacketsPerSecond == null
                ? new List<TimeSpan>(data.Count)
                : null;
        PacketPcapCodec.Write(pcap, data, offsets);
        if (!CanDispatch)
            return [];
        using var command = start(PacketToolCommand.Replay(configuration, pcap.Length));
        try
        {
            Upload(command, pcap, token);
        }
        catch (TimeoutException) when (RemainingDuration <= TimeSpan.Zero)
        {
            return [];
        }

        WaitForNextBurst(token);
        if (!CanDispatch)
            return [];
        var count = Replay(command, data.Count, offsets, token);
        var confirmed = Clock.GetUtcNow().UtcDateTime;
        return data.Take(count).Select(item => item.CloneDetailed(confirmed)).ToArray();
    }

    /// <summary>Waits for the staging acknowledgement before sending any dispatch instruction.</summary>
    private void Upload(IPacketCommand command, MemoryStream pcap, CancellationToken token)
    {
        var remaining = RemainingDuration;
        var timeout =
            _firstDispatch.HasValue && remaining < SetupTimeout ? remaining : SetupTimeout;
        PacketCommand.Stage(
            () =>
            {
                pcap.Position = 0;
                pcap.CopyTo(command.Input);
                command.Input.Flush();
                if (command.Output.ReadByte() != 'P' || !command.Active)
                    throw new IOException("tcpreplay staging failed before dispatch.");
            },
            command.Interrupt,
            timeout,
            token
        );
    }

    /// <summary>Waits only for the portion of the interval left after staging and action policies.</summary>
    private void WaitForNextBurst(CancellationToken token)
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

    /// <summary>Uses the earlier of the recorded or fixed-rate frame limit and the replay deadline.</summary>
    private int Replay(
        IPacketCommand command,
        int frameCount,
        List<TimeSpan>? replayOffsets,
        CancellationToken token
    )
    {
        var remaining = RemainingDuration;
        if (remaining <= TimeSpan.Zero)
            return 0;
        var (limit, expected) = SelectBurst(frameCount, replayOffsets, remaining);

        // Recorded timing can require scanning a large burst. Refresh the budget before dispatch.
        remaining = RemainingDuration;
        if (remaining <= TimeSpan.Zero)
            return 0;
        var budget = configuration.ReplayDurationSeconds.HasValue
            ? (long)Math.Ceiling(remaining.TotalMilliseconds)
            : 0;

        var instruction = Encoding.ASCII.GetBytes(
            FormattableString.Invariant($"{budget} {limit}\n")
        );

        // Start the replay budget after the first upload. Later staging and policy waits count against it.
        _firstDispatch ??= Clock.GetTimestamp();
        var dispatch = Elapsed;
        PacketCommand.Stage(
            () =>
            {
                command.Input.Write(instruction);
                command.Input.Flush();
            },
            command.Interrupt,
            remaining < SetupTimeout ? remaining : SetupTimeout,
            token
        );
        var result = command.Finish(
            (expected < remaining ? expected : remaining) + SetupTimeout,
            token,
            readOutput: true
        );
        var confirmation = Elapsed;

        // A delayed response alone never proves a cutoff. The wrapper reports its own timeout as 124.
        var cutoff = budget > 0 && result.Status == 124;
        if (result.Status != 0 && !cutoff)
            throw new IOException(
                $"tcpreplay failed with exit status {result.Status}. {result.Error}"
            );
        var count = ConfirmedCount(result.Output + "\n" + result.Error, limit, cutoff);
        RecordConfirmation(dispatch, confirmation, count, cutoff || limit < frameCount);
        return count;
    }

    /// <summary>Charges only confirmed frames and stops if another burst cannot start before the deadline.</summary>
    private void RecordConfirmation(
        TimeSpan dispatch,
        TimeSpan confirmation,
        int count,
        bool cutoff
    )
    {
        _sent += count;
        _nextDispatch = NextDispatch(dispatch, confirmation, count);
        _finished =
            cutoff
            || (
                configuration.ReplayDurationSeconds is { } seconds
                && _nextDispatch >= TimeSpan.FromSeconds(seconds)
            );
        logger.LogDebug(
            "Confirmed {Count} packets on {Interface}.",
            count,
            configuration.TransmitInterface
        );
    }

    /// <summary>Chooses a prefix which can start within the current duration budget.</summary>
    private (int Limit, TimeSpan Expected) SelectBurst(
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

    /// <summary>Requires one consistent set of counters even for a tool stopped at its deadline.</summary>
    internal static int ConfirmedCount(string text, int requested, bool timedOut)
    {
        int Counter(string label)
        {
            var matches = Regex.Matches(
                text,
                $@"(?m)^\s*{label} packets:\s*(\d+)\s*$",
                RegexOptions.CultureInvariant
            );
            return
                matches.Count == 1
                && int.TryParse(
                    matches[0].Groups[1].Value,
                    CultureInfo.InvariantCulture,
                    out var value
                )
                ? value
                : throw new IOException(
                    $"Missing or ambiguous tcpreplay {label} packet counter. Replay outcome is unknown."
                );
        }

        var sent = Counter("Successful");
        if (
            Counter("Failed") != 0
            || Counter("Truncated") != 0
            || sent > requested
            || (!timedOut && sent != requested)
        )
            throw new IOException(
                $"tcpreplay could not confirm ordered transmission of all {requested} packets."
            );
        return sent;
    }

    /// <summary>Stops this action and closes its SSH channel.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Disconnect()
    {
        try
        {
            _client?.Dispose();
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Failed to close the replay connection.");
        }
        _client = null;
    }

    /// <summary>Releases the SSH session.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Dispose()
    {
        Disconnect();
        _sendLock.Dispose();
    }
}
