using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Utils.PacketUtils;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols;

/// <summary>Streams binary dumpcap output over SSH without staging a capture file.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public sealed class PacketReaderProtocol(PacketReaderConfig configuration, ILogger logger)
    : IChunkReader,
        IDisposable
{
    private SshClient? _client;
    private IPacketCommand? _command;
    private PacketPcapCodec.Header _header;
    private TimeSpan CommandTimeout => TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);

    /// <summary>Returns null because frames remain binary.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public SerializationType? GetSerializationType() => null;

    /// <summary>Starts this reader and validates its local capture header.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect() => Connect(CancellationToken.None);

    /// <summary>Opens the SSH channel and waits for the classic PCAP header.</summary>
    /// <param name="cancellationToken">Interrupts capture startup after SSH connection.</param>
    /// <remarks>Readiness belongs to this reader. It does not order other session actions.</remarks>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Connect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_client != null)
            throw new InvalidOperationException("Packet capture already connected.");
        _client = PacketConnection.Connect(configuration);
        try
        {
            StartCapture(
                new PacketCommand(
                    _client,
                    PacketToolCommand.Capture(configuration),
                    logger,
                    cancellationToken
                ),
                cancellationToken
            );
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    /// <summary>Validates startup without waiting indefinitely for a peer that closed stdout early.</summary>
    internal void StartCapture(IPacketCommand command, CancellationToken token)
    {
        _command = command;
        try
        {
            PacketCommand.Stage(
                () => _header = PacketPcapCodec.ReadHeader(command.Output),
                command.InterruptRead,
                CommandTimeout,
                token
            );
            if (!command.Active)
                CheckExit(command, token);
        }
        catch (InvalidDataException)
        {
            if (command.Active)
                command.Interrupt();
            else
                CheckExit(command, token);
            throw;
        }
    }

    /// <summary>Returns complete captured frames in their original receive order.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> ReadChunk(TimeSpan timeout) =>
        ReadChunk(timeout, CancellationToken.None);

    /// <summary>Reads complete records until dumpcap exits or capture is idle.</summary>
    /// <param name="timeout">Maximum wait for the next complete record or clean EOF.</param>
    /// <param name="cancellationToken">Interrupts a pending read or final status check.</param>
    /// <remarks>Each read starts a new idle window. A timeout between records ends capture normally.
    /// Disposing the iterator early closes this capture.
    /// A partial record or a nonzero final status fails the action.</remarks>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public IEnumerable<DetailedData<object>> ReadChunk(
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        var command = _command
            ?? throw new InvalidOperationException("Packet capture has not started.");
        var deliveringFrame = false;
        try
        {
            for (long index = 0; ; index++)
            {
                DetailedData<object>? frame = null;
                var reachedEof = false;
                try
                {
                    PacketCommand.Stage(
                        () =>
                        {
                            frame = PacketPcapCodec.ReadFrame(command.Output, _header, index);
                            reachedEof = frame == null;
                        },
                        command.InterruptRead,
                        timeout,
                        cancellationToken
                    );
                }
                catch (TimeoutException) when (reachedEof)
                {
                    // Only a clean record boundary is idle. Preserve any reported tool failure.
                    if (!command.Active)
                        break;
                    // Both shell watchers accept a newline, even when stdin was previously unused.
                    PacketCommand.Stage(
                        () => command.Input.WriteByte((byte)'\n'),
                        command.Interrupt,
                        CommandTimeout,
                        cancellationToken
                    );
                    yield break;
                }
                if (frame == null)
                    break;
                deliveringFrame = true;
                yield return frame;
                deliveringFrame = false;
            }
            CheckExit(command, cancellationToken);
        }
        finally
        {
            try
            {
                // A policy can stop at a yield. Preserve an already reported failure without
                // waiting for an intentionally stopped capture or masking a failed read.
                if (deliveringFrame && !command.Active)
                    CheckExit(command, cancellationToken);
            }
            finally
            {
                Disconnect();
            }
        }
    }

    /// <summary>Checks the tool's final status without decoding binary stdout as text.</summary>
    private void CheckExit(IPacketCommand command, CancellationToken token)
    {
        var result = command.Finish(CommandTimeout, token);
        if (result.Status != 0)
            throw new IOException($"dumpcap failed with status {result.Status}. {result.Error}");
    }

    /// <summary>Stops this capture and releases its private SSH connection.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public void Disconnect()
    {
        _command?.Dispose();
        _command = null;
        try
        {
            _client?.Dispose();
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Failed to close the capture connection.");
        }
        _client = null;
    }

    /// <inheritdoc />
    public void Dispose() => Disconnect();
}
