using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Streams binary dumpcap output over SSH without staging a capture file.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public sealed class PacketReaderProtocol(PacketReaderConfig configuration, ILogger logger) : IChunkReader, IDisposable
{
    private SshClient? _client;
    private PacketCommand? _command;
    private readonly byte[] _header = new byte[24];

    /// <summary>Indicates that the capture process is still running.</summary>
    public bool IsCapturing => _command?.Active == true;

    /// <summary>Returns null because frames remain binary.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public SerializationType? GetSerializationType() => null;

    /// <summary>Starts the packet reader on its own SSH channel.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect() => Connect(CancellationToken.None);

    /// <summary>Starts capture and validates this process's PCAP header before returning.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_client != null) throw new InvalidOperationException("Packet capture already connected.");
        _client = PacketProtocolSupport.Connect(configuration);
        try
        {
            _command = new PacketCommand(_client, PacketProtocolSupport.CaptureCommand(configuration), logger);
            _command.AwaitOutput(_header.Length, TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds), cancellationToken);
            _command.Output.ReadExactly(_header);
            using var header = new MemoryStream(_header, writable: false);
            _ = PacketPcapCodec.Read(header).Any();
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    /// <summary>Returns captured frames in their original receive order.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> ReadChunk(TimeSpan timeout) => ReadChunk(timeout, CancellationToken.None);

    /// <summary>Returns matching frames in capture order, bounded by the consumer timeout.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> ReadChunk(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var command = _command ?? throw new InvalidOperationException("Packet capture has not started.");
        using var stream = new MemoryStream();
        stream.Write(_header);
        var result = command.Finish(timeout, cancellationToken, stream);
        if (result.Status != 0)
            throw new IOException($"dumpcap failed with status {result.Status}. {result.Error}");
        stream.Position = 0;
        foreach (var frame in PacketPcapCodec.Read(stream)) yield return frame;
    }

    /// <summary>Stops this action and closes its SSH channel.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Disconnect()
    {
        _command?.Dispose();
        _command = null;
        _client?.Dispose();
        _client = null;
    }

    /// <summary>Releases the SSH session.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Dispose() => Disconnect();
}
