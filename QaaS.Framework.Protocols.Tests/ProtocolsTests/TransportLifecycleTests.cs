using System.Net;
using System.Net.Sockets;
using System.Reflection;
using QaaS.Framework.Protocols.ConfigurationObjects.Grpc;
using QaaS.Framework.Protocols.ConfigurationObjects.Http;
using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.ConfigurationObjects.Socket;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class TransportLifecycleTests
{
    [Test]
    public void Socket_TcpReader_UsesConfiguredEndpointAndReturnsIndependentPayloads()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var reader = new SocketProtocol(new SocketReaderConfig
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            ProtocolType = ProtocolType.Tcp,
            BufferSize = 65536,
        }, NullLogger.Instance);
        reader.Connect();
        using var peer = listener.AcceptSocket();
        var first = new byte[] { 1, 2, 3, 0 };
        var last = new byte[] { 17, 19 };
        Assert.That(peer.Send(first), Is.EqualTo(first.Length));
        var initial = reader.Read(TimeSpan.FromSeconds(2));
        Assert.That(peer.Send(last), Is.EqualTo(last.Length));
        var next = reader.Read(TimeSpan.FromSeconds(2));
        Assert.That(initial!.Body, Is.EqualTo(first));
        Assert.That(next!.Body, Is.EqualTo(last));
        Assert.That(initial.Body, Is.Not.SameAs(next.Body));
        Assert.That(reader.Read(TimeSpan.FromMilliseconds(10)), Is.Null);
        reader.Disconnect();
    }

    [Test]
    public void Socket_TcpReader_HandlesFullBuffersAndShortTailWithoutReusingPayloads()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        const int bufferSize = 257;
        using var reader = new SocketProtocol(
            new SocketReaderConfig
            {
                Host = "127.0.0.1",
                Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                ProtocolType = ProtocolType.Tcp,
                BufferSize = bufferSize,
            },
            NullLogger.Instance
        );
        reader.Connect();
        using var peer = listener.AcceptSocket();
        var payload = new byte[bufferSize * 3 + 5];
        new Random(5).NextBytes(payload);
        var sent = 0;
        while (sent < payload.Length)
        {
            var count = peer.Send(payload.AsSpan(sent));
            Assert.That(count, Is.Positive);
            sent += count;
        }
        peer.Shutdown(SocketShutdown.Send);

        var packets = new List<byte[]>();
        while (reader.Read(TimeSpan.FromSeconds(2)) is { } message)
        {
            var bytes = (byte[])message.Body!;
            Assert.That(bytes.Length, Is.InRange(1, bufferSize));
            packets.Add(bytes);
        }
        Assert.That(packets, Has.Count.GreaterThanOrEqualTo(4));
        Assert.That(packets.SelectMany(bytes => bytes), Is.EqualTo(payload));
    }

    [TestCase(ProtocolType.Tcp)]
    [TestCase(ProtocolType.Unspecified)]
    public void Socket_StreamSender_PreservesTcpOptions(ProtocolType protocol)
    {
        using var writer = new SocketProtocol(
            new SocketSenderConfig
            {
                ProtocolType = protocol,
                SocketType = SocketType.Stream,
                NagleAlgorithm = false,
                LingerTimeSeconds = 3,
            },
            NullLogger.Instance
        );
        var socket = (Socket)typeof(SocketProtocol)
            .GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(writer)!;
        Assert.That(socket.NoDelay, Is.True);
        Assert.That(socket.LingerState?.Enabled, Is.True);
        Assert.That(socket.LingerState?.LingerTime, Is.EqualTo(3));
    }

    [Test]
    public void Socket_TimeoutRangeAndZeroArePreserved()
    {
        using var reader = new BufferedReader();
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Read(TimeSpan.FromMilliseconds(-2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Read(TimeSpan.FromDays(55)));
        Assert.That(reader.Read(TimeSpan.Zero), Is.Null);
        Assert.That(reader.Calls, Is.Zero);
        Assert.That(reader.Read(Timeout.InfiniteTimeSpan)?.Body, Is.EqualTo(new byte[] { 9 }));
        Assert.That(reader.Calls, Is.EqualTo(1));
    }

    private sealed class BufferedReader()
        : SocketProtocol(new SocketReaderConfig { ProtocolType = ProtocolType.Tcp }, NullLogger.Instance)
    {
        public int Calls { get; private set; }

        protected override Span<byte> GetMessage()
        {
            Calls++;
            return new byte[] { 9 };
        }
    }

    [Test]
    public void Socket_DatagramSender_DoesNotApplyTcpOnlyOptions()
    {
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        peer.ReceiveTimeout = 2000;
        using var writer = new SocketProtocol(new SocketSenderConfig
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)peer.LocalEndPoint!).Port,
            ProtocolType = ProtocolType.Udp,
            SocketType = SocketType.Dgram,
        }, NullLogger.Instance);
        var payload = new byte[] { 3, 5, 8, 0, 0 };
        writer.Connect();
        var ack = writer.Send(new Data<object> { Body = payload });
        var bytes = new byte[32];
        var length = peer.Receive(bytes);
        Assert.That(bytes[..length], Is.EqualTo(payload));
        Assert.That(ack.Body, Is.SameAs(payload));
        writer.Disconnect();
    }

    [Test]
    public void Socket_EmptyDatagram_DoesNotHideTheFollowingPayload()
    {
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var reader = new SocketProtocol(new SocketReaderConfig
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)peer.LocalEndPoint!).Port,
            ProtocolType = ProtocolType.Udp,
            SocketType = SocketType.Dgram,
            BufferSize = 65536,
        }, NullLogger.Instance);
        reader.Connect();
        var socket = (Socket)typeof(SocketProtocol)
            .GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reader)!;
        var payload = new byte[] { 0, 1, 2, 3, 0 };
        peer.SendTo(Array.Empty<byte>(), socket.LocalEndPoint!);
        peer.SendTo(payload, socket.LocalEndPoint!);

        Assert.That(reader.Read(TimeSpan.FromMilliseconds(500))?.Body, Is.EqualTo(payload));
        Assert.That(reader.Read(TimeSpan.FromMilliseconds(10)), Is.Null);
        reader.Disconnect();
    }

    [Test]
    public async Task Grpc_ExplicitDisposalIsIdempotentAndStopsTheChannel()
    {
        var configuration = new GrpcTransactorConfig
        {
            Host = "127.0.0.1",
            Port = 1,
            AssemblyName = typeof(FakeGrpcService).Assembly.GetName().Name,
            ProtoNameSpace = typeof(FakeGrpcService).Namespace,
            ServiceName = nameof(FakeGrpcService),
            RpcName = nameof(FakeGrpcService.FakeGrpcServiceClient.Echo)
        };
        var client = new GrpcProtocol(configuration, NullLogger.Instance, TimeSpan.FromSeconds(1));
        Assert.That(client, Is.InstanceOf<IAsyncDisposable>());
        var channel = (Grpc.Core.Channel)typeof(GrpcProtocol)
            .GetField("_channel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        await client.DisposeAsync();
        client.Dispose();
        Assert.That(channel.State, Is.EqualTo(Grpc.Core.ChannelState.Shutdown));
        Assert.Throws<ObjectDisposedException>(() =>
            client.Transact(new Data<object> { Body = new Google.Protobuf.WellKnownTypes.StringValue() }));
    }

    [Test]
    public void Http_DisabledDebugDoesNotHideInvalidBody()
    {
        using var client = new HttpProtocol(new HttpTransactorConfig
        {
            BaseAddress = "http://127.0.0.1",
            Port = 1,
            Route = "echo",
            Method = HttpMethods.Post
        }, NullLogger.Instance, TimeSpan.FromMilliseconds(50));

        var error = Assert.Throws<InvalidCastException>(() => client.Transact(new Data<object> { Body = 7 }));
        Assert.That(error!.InnerException, Is.InstanceOf<InvalidCastException>());
    }
}
