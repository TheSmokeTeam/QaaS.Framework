using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>
/// Captures packets on a remote network bench over SSH.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public sealed class PacketReaderProtocol : IChunkReader, IDisposable
{
    private readonly PacketReaderConfig _configuration;
    private readonly ILogger _logger;
    private SshClient? _ssh;
    private SftpClient? _sftp;
    private string? _capturePath;
    private string? _pidPath;
    private string? _outputPath;
    private string? _errorPath;
    private bool _captureStarted;

    /// <summary>Creates a packet reader for the supplied remote bench configuration.</summary>
    public PacketReaderProtocol(PacketReaderConfig configuration, ILogger logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>Returns null because packet chunks are already raw bytes.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public SerializationType? GetSerializationType() => null;

    /// <summary>Connects to the remote packet bench and starts a capture.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect()
    {
        var id = Guid.NewGuid().ToString("N");
        _capturePath = CombineRemotePath($"qaas-capture-{id}.pcap");
        _pidPath = CombineRemotePath($"qaas-capture-{id}.pid");
        _outputPath = CombineRemotePath($"qaas-capture-{id}.out");
        _errorPath = CombineRemotePath($"qaas-capture-{id}.err");

        _ssh = new SshClient(PacketProtocolSupport.CreateConnection(_configuration));
        _sftp = new SftpClient(PacketProtocolSupport.CreateConnection(_configuration));
        try
        {
            _ssh.Connect();
            _sftp.Connect();
            var ready = PacketProtocolSupport.RunCommand(
                _ssh,
                _configuration,
                PacketProtocolSupport.BuildCaptureStartCommand(
                    _configuration,
                    _capturePath,
                    _pidPath,
                    _outputPath,
                    _errorPath));
            if (ready.ExitStatus is not 0)
                throw new IOException($"dumpcap failed to start with exit code {ready.ExitStatus}: {ready.Error}");
            _captureStarted = true;
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    /// <summary>Waits for capture completion and returns the captured packet chunk.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> ReadChunk(TimeSpan timeout)
    {
        EnsureConnected();
        var wait = PacketProtocolSupport.RunCommand(
            _ssh!,
            _configuration,
            PacketProtocolSupport.BuildCaptureWaitCommand(
                _configuration,
                _pidPath!,
                _errorPath!,
                timeout),
            timeout + TimeSpan.FromSeconds(5));
        if (wait.ExitStatus is 124)
        {
            StopCapture();
            throw new TimeoutException($"dumpcap did not finish within {timeout}.");
        }

        if (wait.ExitStatus is not 0)
            throw new IOException($"dumpcap failed with exit code {wait.ExitStatus}: {wait.Error}");

        using var stream = new MemoryStream();
        _sftp!.DownloadFile(_capturePath!, stream);
        stream.Position = 0;
        var packets = PacketPcapCodec.Read(stream).ToArray();
        _logger.LogDebug("Captured {PacketCount} packets on {CaptureInterface}.", packets.Length, _configuration.CaptureInterface);
        CleanupRemoteFiles();
        _captureStarted = false;
        return packets;
    }

    /// <summary>Stops any active capture, removes temporary files, and disconnects.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Disconnect()
    {
        if (_captureStarted)
            StopCapture();
        CleanupRemoteFiles();
        _sftp?.Disconnect();
        _ssh?.Disconnect();
        _sftp?.Dispose();
        _ssh?.Dispose();
        _sftp = null;
        _ssh = null;
    }

    /// <summary>Disconnects and disposes the packet reader.</summary>
    public void Dispose() => Disconnect();

    private void StopCapture()
    {
        try
        {
            if (_ssh?.IsConnected == true && _pidPath is not null)
                PacketProtocolSupport.RunCommand(
                    _ssh,
                    _configuration,
                    PacketProtocolSupport.BuildCaptureStopCommand(_configuration, _pidPath));
        }
        finally
        {
            _captureStarted = false;
        }
    }

    private void CleanupRemoteFiles()
    {
        if (_ssh?.IsConnected != true)
            return;

        var paths = new[] { _capturePath, _pidPath, _outputPath, _errorPath }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToArray();
        if (paths.Length > 0)
            PacketProtocolSupport.RunCommand(
                _ssh,
                _configuration,
                PacketProtocolSupport.BuildDeleteCommand(_configuration, paths));
    }

    private string CombineRemotePath(string fileName) =>
        $"{_configuration.RemoteTempDirectory.TrimEnd('/', '\\')}/{fileName}";

    private void EnsureConnected()
    {
        if (_ssh?.IsConnected != true || _sftp?.IsConnected != true || !_captureStarted)
            throw new InvalidOperationException("Packet reader is not capturing on the remote bench.");
    }
}
