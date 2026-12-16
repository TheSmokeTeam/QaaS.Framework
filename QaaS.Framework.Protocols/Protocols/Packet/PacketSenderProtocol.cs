using System.Diagnostics;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>
/// Replays packet chunks on a remote network bench over SSH.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public sealed class PacketSenderProtocol : IControlledChunkSender, IDisposable
{
    private readonly PacketSenderConfig _configuration;
    private readonly ILogger _logger;
    private SshClient? _ssh;
    private SftpClient? _sftp;
    private Stopwatch? _replayStopwatch;
    private long _replayedPacketCount;
    private bool _hasReplayedBurst;

    /// <summary>Creates a packet sender for the supplied remote bench configuration.</summary>
    public PacketSenderProtocol(PacketSenderConfig configuration, ILogger logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>Returns null because packet chunks are already raw bytes.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public SerializationType? GetSerializationType() => null;

    /// <summary>Connects to the remote packet bench and prepares its temporary directory.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect()
    {
        var connection = PacketProtocolSupport.CreateConnection(_configuration);
        _ssh = new SshClient(connection);
        _sftp = new SftpClient(PacketProtocolSupport.CreateConnection(_configuration));
        try
        {
            _ssh.Connect();
            _sftp.Connect();
            var ensureDirectory = PacketRemoteCommands.BuildEnsureDirectoryCommand(_configuration);
            var directoryResult = PacketProtocolSupport.RunCommand(_ssh, _configuration, ensureDirectory);
            if (directoryResult.ExitStatus is not 0)
                throw new IOException($"Failed to prepare the remote packet directory: {directoryResult.Error}");
            _replayStopwatch = Stopwatch.StartNew();
            _replayedPacketCount = 0;
            _hasReplayedBurst = false;
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    /// <summary>Uploads and replays one packet chunk, preserving packet metadata in the result.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend)
    {
        return SendChunkWithControl(chunkDataToSend).SentData;
    }

    /// <inheritdoc />
    public ControlledChunkSendResult SendChunkWithControl(IEnumerable<Data<object>> chunkDataToSend)
    {
        ArgumentNullException.ThrowIfNull(chunkDataToSend);
        EnsureConnected();
        var data = chunkDataToSend.ToList();
        if (data.Count == 0)
            return new ControlledChunkSendResult([], false);

        if (ReplayLimitReached())
            return new ControlledChunkSendResult([], true);

        var allowedCount = _configuration.PacketCount is { } packetCount
            ? Math.Min(data.Count, packetCount - _replayedPacketCount)
            : data.Count;
        if (allowedCount <= 0)
            return new ControlledChunkSendResult([], true);

        var replayData = data.Take((int)allowedCount).ToArray();
        ReplayBurst(replayData);
        _replayedPacketCount += replayData.Length;
        _hasReplayedBurst = true;

        var sentData = replayData.Select(item => new DetailedData<object>
        {
            Body = item.Body,
            MetaData = item.MetaData,
            Timestamp = item.MetaData?.Packet?.TimestampUtc
        }).ToArray();
        var shouldStop = allowedCount < data.Count || ReplayLimitReached();
        return new ControlledChunkSendResult(sentData, shouldStop);
    }

    /// <summary>Disconnects from the remote packet bench and disposes its clients.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Disconnect()
    {
        _sftp?.Disconnect();
        _ssh?.Disconnect();
        _sftp?.Dispose();
        _ssh?.Dispose();
        _sftp = null;
        _ssh = null;
        _replayStopwatch = null;
        _replayedPacketCount = 0;
        _hasReplayedBurst = false;
    }

    /// <summary>Disconnects and disposes the packet sender.</summary>
    public void Dispose() => Disconnect();

    private string CombineRemotePath(string fileName) =>
        $"{_configuration.RemoteTempDirectory.TrimEnd('/', '\\')}/{fileName}";

    private void TryDelete(string path)
    {
        try
        {
            if (_sftp?.IsConnected == true && _sftp.Exists(path))
                _sftp.DeleteFile(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete remote packet replay file {RemotePath}.", path);
        }
    }

    private void EnsureConnected()
    {
        if (_ssh?.IsConnected != true || _sftp?.IsConnected != true)
            throw new InvalidOperationException("Packet sender is not connected to the remote bench.");
    }

    private bool ReplayLimitReached() =>
        (_configuration.PacketCount is { } packetCount && _replayedPacketCount >= packetCount)
        || (_configuration.DurationSeconds is { } durationSeconds
            && _replayStopwatch?.Elapsed >= TimeSpan.FromSeconds(durationSeconds));

    private void ReplayBurst(IReadOnlyList<Data<object>> data)
    {
        var fileName = $"qaas-replay-{Guid.NewGuid():N}.pcap";
        var remotePath = CombineRemotePath(fileName);
        try
        {
            using var stream = new MemoryStream(PacketPcapCodec.Write(data));
            _sftp!.UploadFile(stream, remotePath, canOverride: true);
            var command = PacketProtocolSupport.RunCommand(
                _ssh!,
                _configuration,
                PacketRemoteCommands.BuildReplayCommand(_configuration, remotePath, _hasReplayedBurst));
            if (command.ExitStatus is not 0)
                throw new IOException($"tcpreplay failed with exit code {command.ExitStatus}: {command.Error}");

            _logger.LogDebug("Replayed {PacketCount} packets on {TransmitInterface}.", data.Count, _configuration.TransmitInterface);
        }
        finally
        {
            TryDelete(remotePath);
        }
    }
}
