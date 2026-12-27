using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Stages and replays packet bursts with tcpreplay over SSH.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public sealed class PacketSenderProtocol(PacketSenderConfig configuration, ILogger logger)
    : IChunkSender,
        IDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private SshClient? _client;
    internal PacketReplaySchedule Schedule { get; } = new(configuration);
    private TimeSpan SetupTimeout => TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);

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
        Schedule.Reset();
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
        if (!Schedule.CanDispatch)
            return [];
        if (Schedule.RemainingItems is { } remaining && remaining < int.MaxValue)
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
        if (!Schedule.CanDispatch)
            return [];
        using var command = start(PacketToolCommand.Replay(configuration, pcap.Length));
        try
        {
            Upload(command, pcap, token);
        }
        catch (TimeoutException) when (Schedule.Remaining <= TimeSpan.Zero)
        {
            return [];
        }

        Schedule.WaitForNextBurst(token);
        if (!Schedule.CanDispatch)
            return [];
        var count = Replay(command, data.Count, offsets, token);
        var confirmed = Schedule.Clock.GetUtcNow().UtcDateTime;
        return data.Take(count).Select(item => item.CloneDetailed(confirmed)).ToArray();
    }

    /// <summary>Waits for the staging acknowledgement before sending any dispatch instruction.</summary>
    private void Upload(IPacketCommand command, MemoryStream pcap, CancellationToken token)
    {
        var timeout =
            Schedule.Started && Schedule.Remaining < SetupTimeout
                ? Schedule.Remaining
                : SetupTimeout;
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

    /// <summary>Uses the earlier of the recorded or fixed-rate frame limit and the replay deadline.</summary>
    private int Replay(
        IPacketCommand command,
        int frameCount,
        List<TimeSpan>? replayOffsets,
        CancellationToken token
    )
    {
        var remaining = Schedule.Remaining;
        if (remaining <= TimeSpan.Zero)
            return 0;
        var (limit, expected) = Schedule.SelectBurst(frameCount, replayOffsets, remaining);

        // Recorded timing can require scanning a large burst. Refresh the budget before dispatch.
        remaining = Schedule.Remaining;
        if (remaining <= TimeSpan.Zero)
            return 0;
        var budget = configuration.ReplayDurationSeconds.HasValue
            ? (long)Math.Ceiling(remaining.TotalMilliseconds)
            : 0;

        var instruction = Encoding.ASCII.GetBytes(
            FormattableString.Invariant($"{budget} {limit}\n")
        );
        var dispatch = Schedule.Dispatch();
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
        var confirmation = Schedule.Elapsed;
        // A delayed response alone never proves a cutoff. The wrapper reports its own timeout as 124.
        var cutoff = budget > 0 && result.Status == 124;
        if (result.Status != 0 && !cutoff)
            throw new IOException(
                $"tcpreplay failed with exit status {result.Status}. {result.Error}"
            );
        var count = ConfirmedCount(result.Output + "\n" + result.Error, limit, cutoff);
        Schedule.Confirm(dispatch, confirmation, count, cutoff || limit < frameCount);
        logger.LogDebug(
            "Confirmed {Count} packets on {Interface}.",
            count,
            configuration.TransmitInterface
        );
        return count;
    }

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
