using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Socket;
using QaaS.Framework.SDK.Extensions;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.Protocols.Protocols;

public class SocketProtocol : IReader, ISender, IDisposable
{
    private readonly ILogger _logger;
    private readonly object _sendLock = new();

    private readonly Socket? _socket;
    private readonly string? _socketHost;
    private readonly int? _socketPort;
    private readonly int? _bufferSize;

    public SocketProtocol(SocketReaderConfig configuration, ILogger logger)
    {
        _logger = logger;
        _socket = new Socket(
            configuration.AddressFamily,
            configuration.SocketType,
            configuration.ProtocolType!.Value
        )
        {
            ReceiveBufferSize = configuration.BufferSize,
            ReceiveTimeout = configuration.ReceiveTimeoutMs,
        };
        _bufferSize = configuration.BufferSize;
        _socketHost = configuration.Host;
        _socketPort = configuration.Port;
    }

    public SocketProtocol(SocketSenderConfig configuration, ILogger logger)
    {
        _logger = logger;
        _socket = new Socket(
            configuration.AddressFamily,
            configuration.SocketType,
            configuration.ProtocolType!.Value
        )
        {
            SendBufferSize = configuration.BufferSize,
            SendTimeout = configuration.SendTimeoutMs,
        };
        if (configuration.SocketType == SocketType.Stream)
        {
            _socket.NoDelay = !configuration.NagleAlgorithm;
            _socket.LingerState = new LingerOption(
                configuration.LingerTimeSeconds.HasValue,
                configuration.LingerTimeSeconds ?? 0
            );
        }
        _socketHost = configuration.Host;
        _socketPort = configuration.Port;
    }

    public SerializationType? GetSerializationType() => null;

    public DetailedData<object>? Read(TimeSpan timeout)
    {
        // Poll already waits against this deadline. Avoid scheduling a timer per packet.
        // Keep the runtime's validation and cancellation rules for special timeouts.
        using var specialTimeout = timeout.TotalMilliseconds is >= 1 and < uint.MaxValue
            ? null
            : new CancellationTokenSource(timeout);
        var start = Stopwatch.GetTimestamp();
        while (
            specialTimeout is null
                ? Stopwatch.GetElapsedTime(start) < timeout
                : !specialTimeout.IsCancellationRequested
        )
        {
            // Getting the message buffer from Socket communication.
            if (_socket is { Available: 0, Connected: true })
            {
                var remaining = timeout - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero)
                    return null;
                if (
                    !_socket.Poll(
                        (int)Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalMicroseconds)),
                        SelectMode.SelectRead
                    )
                )
                    continue;
            }
            var message = ReceivePayload();
            if (message.Length <= 0)
            {
                if (_socket?.SocketType == SocketType.Stream)
                    return null;
                continue;
            }
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Received {NumberOfReceivedBytes} bytes from socket", message.Length);
            return new DetailedData<object>
            {
                Body = message,
                Timestamp = DateTime.UtcNow,
            };
        }

        return null;
    }

    private byte[] ReceivePayload()
    {
        // Subclasses own the span returned by their virtual reader. Never pool it.
        if (GetType() != typeof(SocketProtocol))
            return GetMessage().ToArray();

        var length = _bufferSize!.Value;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            // A pool bucket can exceed the configured message boundary.
            return Receive(buffer.AsSpan(0, length)).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>
    /// Receives one socket buffer. Overrides may supply their own message source.
    /// </summary>
    protected virtual Span<byte> GetMessage() => Receive(new byte[_bufferSize!.Value]);

    private Span<byte> Receive(Span<byte> buffer)
    {
        var bytesReceived = _socket!.Receive(buffer);
        return buffer[..bytesReceived];
    }

    public DetailedData<object> Send(Data<object> dataToSend)
    {
        var body = dataToSend.GetByteBody() ?? [];
        lock (_sendLock)
            SendAll(
                body.Length,
                _socket!.SocketType == SocketType.Stream,
                (Socket: _socket, Body: body),
                static (state, offset, count) => state.Socket.Send(state.Body, offset, count, SocketFlags.None)
            );
        return dataToSend.CloneDetailed();
    }

    internal static void SendAll(int length, bool stream, Func<int, int, int> send) =>
        SendAll(length, stream, send, static (callback, offset, count) => callback(offset, count));

    private static void SendAll<TState>(
        int length,
        bool stream,
        TState state,
        Func<TState, int, int, int> send
    )
    {
        var offset = 0;
        do
        {
            var written = send(state, offset, length - offset);
            if (written < 0 || written > length - offset || (written == 0 && offset < length))
                throw new IOException("Socket closed before the entire payload was sent.");
            offset += written;
            if (!stream && offset != length)
                throw new IOException("Socket did not send the entire datagram.");
        } while (offset < length);
    }

    public void Connect()
    {
        _socket?.Connect(_socketHost!, _socketPort!.Value);
    }

    public void Disconnect()
    {
        _socket?.Shutdown(SocketShutdown.Both);
        _socket?.Close();
    }

    public void Dispose()
    {
        _socket?.Dispose();
    }
}
