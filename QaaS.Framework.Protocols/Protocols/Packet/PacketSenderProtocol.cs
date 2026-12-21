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
    private TimeSpan Remaining => configuration.ReplayDurationSeconds is { } seconds
        ? TimeSpan.FromSeconds(seconds) - _replay.Elapsed : TimeSpan.MaxValue;

    /// <summary>Indicates that a configured packet count or duration has been reached.</summary>
    public bool ReplayComplete => _durationReached || _sent >= configuration.GetReplayLimit() || Remaining <= TimeSpan.Zero;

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
        SendChunk(chunkDataToSend, null, CancellationToken.None);

    /// <summary>Stages one PCAP and invokes the readiness callback immediately before first dispatch.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IReadOnlyList<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend,
        Action? beforeFirstReplay, CancellationToken cancellationToken)
    {
        var client = _client ?? throw new InvalidOperationException("Packet sender is not connected.");
        cancellationToken.ThrowIfCancellationRequested();
        if (ReplayComplete) return [];
        if (configuration.GetReplayLimit() is { } max && max - _sent < int.MaxValue)
            chunkDataToSend = chunkDataToSend.Take((int)(max - _sent));
        var data = chunkDataToSend.ToList();
        if (data.Count == 0) return [];
        if (_lastBurstEnd.HasValue && configuration.BurstPauseMs > 0)
        {
            var pause = TimeSpan.FromMilliseconds(configuration.BurstPauseMs) - (_replay.Elapsed - _lastBurstEnd.Value);
            var available = Remaining;
            if (available <= pause)
            {
                _durationReached = true;
                return [];
            }
            if (pause > TimeSpan.Zero && cancellationToken.WaitHandle.WaitOne((int)Math.Ceiling(pause.TotalMilliseconds)))
                cancellationToken.ThrowIfCancellationRequested();
        }
        if (ReplayComplete) return [];

        using var pcap = new MemoryStream();
        PacketPcapCodec.Write(pcap, data);
        var setupTimeout = TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);
        using var command = new PacketCommand(client, PacketProtocolSupport.ReplayCommand(configuration, pcap.Length), logger);
        var stageBudget = _replay.IsRunning && Remaining < setupTimeout ? Remaining : setupTimeout;
        try
        {
            PacketCommand.Stage(() =>
            {
                pcap.Position = 0;
                pcap.CopyTo(command.Input);
                command.Input.Flush();
                command.AwaitOutput(1, stageBudget, cancellationToken);
            }, () =>
            {
                try { client.Disconnect(); }
                catch (Exception error) { logger.LogWarning(error, "Failed to interrupt the packet upload."); }
            }, stageBudget, cancellationToken);
        }
        catch (TimeoutException) when (_replay.IsRunning && Remaining <= TimeSpan.Zero)
        {
            return [];
        }
        if (command.Output.ReadByte() != 'P' || !command.Active)
            throw new IOException("tcpreplay staging failed before dispatch.");
        if (!_replay.IsRunning) beforeFirstReplay?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        if (ReplayComplete) return [];

        var remaining = Remaining;
        if (remaining <= TimeSpan.Zero) return [];
        var budget = configuration.ReplayDurationSeconds.HasValue ? (long)Math.Ceiling(remaining.TotalMilliseconds) : 0;
        var limit = (int)Math.Min(data.Count, Math.Ceiling(remaining.TotalSeconds * configuration.ReplayRatePacketsPerSecond));
        var expected = TimeSpan.FromSeconds((double)limit / configuration.ReplayRatePacketsPerSecond);
        if (!_replay.IsRunning) _replay.Start();
        command.Input.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{budget} {limit}\n")));
        command.Input.Flush();
        var result = command.Finish((expected < remaining ? expected : remaining) + setupTimeout, cancellationToken);
        _lastBurstEnd = _replay.Elapsed;
        var timedOut = budget > 0 && (result.Status == 124 || Remaining <= TimeSpan.Zero);
        if (result.Status != 0 && !(timedOut && result.Status == 124))
            throw new IOException($"tcpreplay failed with exit status {result.Status}. {result.Error}");
        var count = ConfirmedCount(result.Output + "\n" + result.Error, limit, timedOut);
        _durationReached = timedOut || limit < data.Count;
        _sent += count;
        logger.LogDebug("Confirmed {Count} packets on {Interface}.", count, configuration.TransmitInterface);
        return data.Take(count).Select(item => new DetailedData<object>
        {
            Body = item.Body,
            MetaData = item.MetaData,
            Timestamp = item.MetaData?.Packet?.TimestampUtc
        }).ToArray();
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
