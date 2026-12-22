using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Stages and replays ordered packet bursts with tcpreplay over SSH.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public sealed class PacketSenderProtocol(PacketSenderConfig configuration, ILogger logger) : IChunkSender, IDisposable
{
    private SshClient? _client;
    private readonly Stopwatch _replay = new();
    private TimeSpan? _lastBurstEnd;
    private long _sent;
    private bool _durationReached;
    private TimeSpan SetupTimeout => TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);
    private TimeSpan Remaining => configuration.ReplayDurationSeconds is { } seconds
        ? TimeSpan.FromSeconds(seconds) - _replay.Elapsed : TimeSpan.MaxValue;

    /// <summary>Limits source selection by packet count and, with a fixed rate, by replay duration.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public static long? GetReplayLimit(PacketSenderConfig config)
    {
        if (config.ReplayDurationSeconds is not { } seconds || config.ReplayRatePacketsPerSecond is not { } rate)
            return config.ReplayPacketCount;
        var timed = (long)seconds * rate;
        return config.ReplayPacketCount is { } count ? Math.Min(count, timed) : timed;
    }

    /// <summary>Indicates that a configured packet count or duration has been reached.</summary>
    public bool ReplayComplete => _durationReached || _sent >= GetReplayLimit(configuration) || Remaining <= TimeSpan.Zero;

    /// <summary>Returns null because frames remain binary.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public SerializationType? GetSerializationType() => null;

    /// <summary>Starts the packet sender on its own SSH channel.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect()
    {
        if (_client != null) throw new InvalidOperationException("Packet sender already connected.");
        _client = PacketProtocolSupport.Connect(configuration);
        _replay.Reset();
        _lastBurstEnd = null;
        _durationReached = false;
        _sent = 0;
    }

    /// <summary>Stages a burst and returns the confirmed replayed frames.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend) =>
        SendChunk(chunkDataToSend, CancellationToken.None);

    /// <summary>Stages and replays a packet burst with cancellation support.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IReadOnlyList<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend,
        CancellationToken cancellationToken)
    {
        var client = _client ?? throw new InvalidOperationException("Packet sender is not connected.");
        cancellationToken.ThrowIfCancellationRequested();
        if (ReplayComplete) return [];
        if (GetReplayLimit(configuration) is { } max && max - _sent < int.MaxValue)
            chunkDataToSend = chunkDataToSend.Take((int)(max - _sent));
        var data = chunkDataToSend.ToList();
        if (data.Count == 0) return [];
        WaitForNextBurst(cancellationToken);
        if (ReplayComplete) return [];

        using var pcap = new MemoryStream();
        var replayOffsets = configuration.ReplayRatePacketsPerSecond == null ? new List<TimeSpan>(data.Count) : null;
        PacketPcapCodec.Write(pcap, data, replayOffsets);
        var script = PacketProtocolSupport.ReplayCommand(configuration, pcap.Length);
        using var command = new PacketCommand(client, script, logger);
        var timeout = _replay.IsRunning && Remaining < SetupTimeout ? Remaining : SetupTimeout;
        try
        {
            command.Upload(pcap, timeout, cancellationToken);
        }
        catch (TimeoutException) when (ReplayComplete)
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (ReplayComplete) return [];

        var count = Replay(command, data.Count, replayOffsets, cancellationToken);
        var confirmationTime = DateTime.UtcNow;
        return data.Take(count).Select(item => item.CloneDetailed(confirmationTime)).ToArray();
    }

    private void WaitForNextBurst(CancellationToken token)
    {
        if (!_lastBurstEnd.HasValue || configuration.BurstPauseMs == 0) return;

        var sinceLastBurst = _replay.Elapsed - _lastBurstEnd.Value;
        var pause = TimeSpan.FromMilliseconds(configuration.BurstPauseMs) - sinceLastBurst;
        if (Remaining <= pause)
        {
            _durationReached = true;
            return;
        }

        if (pause > TimeSpan.Zero && token.WaitHandle.WaitOne((int)Math.Ceiling(pause.TotalMilliseconds)))
            token.ThrowIfCancellationRequested();
    }

    private int Replay(PacketCommand command, int frameCount, List<TimeSpan>? replayOffsets, CancellationToken cancellationToken)
    {
        var remaining = Remaining;
        if (remaining <= TimeSpan.Zero) return 0;
        var budget = configuration.ReplayDurationSeconds.HasValue ? (long)Math.Ceiling(remaining.TotalMilliseconds) : 0;
        int limit;
        TimeSpan expected;
        if (configuration.ReplayRatePacketsPerSecond is { } rate)
        {
            limit = (int)Math.Min(frameCount, Math.Ceiling(remaining.TotalSeconds * rate));
            expected = TimeSpan.FromSeconds((double)limit / rate);
        }
        else
        {
            var offsets = replayOffsets!;
            limit = offsets.FindIndex(offset => offset >= remaining);
            if (limit < 0) limit = frameCount;
            expected = offsets[limit - 1];
        }
        if (!_replay.IsRunning) _replay.Start();
        command.Input.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{budget} {limit}\n")));
        command.Input.Flush();
        var result = command.Finish((expected < remaining ? expected : remaining) + SetupTimeout, cancellationToken);
        _lastBurstEnd = _replay.Elapsed;
        var timedOut = budget > 0 && (result.Status == 124 || Remaining <= TimeSpan.Zero);
        if (result.Status != 0 && !(timedOut && result.Status == 124))
            throw new IOException($"tcpreplay failed with exit status {result.Status}. {result.Error}");
        var count = ConfirmedCount(result.Output + "\n" + result.Error, limit, timedOut);
        _durationReached = timedOut || limit < frameCount;
        _sent += count;
        logger.LogDebug("Confirmed {Count} packets on {Interface}.", count, configuration.TransmitInterface);
        return count;
    }

    internal static int ConfirmedCount(string text, int requested, bool timedOut)
    {
        int Counter(string label)
        {
            var match = Regex.Match(text, $@"(?m)^\s*{label} packets:\s*(\d+)\s*$", RegexOptions.CultureInvariant);
            return int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var value)
                ? value : throw new IOException($"Missing tcpreplay {label} packet counter. Replay outcome is unknown.");
        }

        var sent = Counter("Successful");
        if (Counter("Failed") != 0 || Counter("Truncated") != 0 || sent > requested || (!timedOut && sent != requested))
            throw new IOException($"tcpreplay could not confirm ordered transmission of all {requested} packets.");
        return sent;
    }

    /// <summary>Stops this action and closes its SSH channel.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Disconnect()
    {
        _client?.Dispose();
        _client = null;
        _replay.Stop();
    }

    /// <summary>Releases the SSH session.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Dispose() => Disconnect();
}
