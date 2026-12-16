using System.Reflection;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.ConfigurationObjects.Grpc;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class AsyncGrpcTests
{
    private static GrpcProtocol Client(string method = "Echo") => new(
        new GrpcTransactorConfig
        {
            Host = "127.0.0.1",
            Port = 5001,
            AssemblyName = typeof(AsyncFixture).Assembly.GetName().Name,
            ProtoNameSpace = typeof(AsyncFixture).Namespace,
            ServiceName = nameof(AsyncFixture),
            RpcName = method
        },
        NullLogger.Instance,
        TimeSpan.FromSeconds(5));

    [Test]
    public async Task TransactAsync_UsesCallOptionsAndKeepsInputAndResponseTypes()
    {
        await using var client = Client();
        var input = new Data<object> { Body = new StringValue { Value = "hello" } };
        var (sent, reply) = await client.TransactAsync(input);

        Assert.That(sent.Body, Is.SameAs(input.Body));
        Assert.That(reply?.Body, Is.EqualTo(new Int32Value { Value = 5 }));
        Assert.That(reply?.Timestamp, Is.GreaterThanOrEqualTo(sent.Timestamp!.Value));
        Assert.ThrowsAsync<ArgumentException>(() => client.TransactAsync(new Data<object>()));
        Assert.ThrowsAsync<ArgumentException>(() => client.TransactAsync(new Data<object> { Body = 5 }));
    }

    [TestCase("deadline")]
    [TestCase("immediate")]
    public async Task TransactAsync_DeadlineKeepsTheRequestWithoutAReply(string text)
    {
        await using var client = Client();
        var input = new Data<object> { Body = new StringValue { Value = text } };
        var (sent, reply) = await client.TransactAsync(input);

        Assert.That(sent.Body, Is.SameAs(input.Body));
        Assert.That(sent.Timestamp, Is.Not.Null);
        Assert.That(reply, Is.Null);
    }

    [Test]
    public async Task TransactAsync_FaultAndDisposalKeepTheirClassifications()
    {
        var input = new Data<object> { Body = new StringValue { Value = "fault" } };
        var client = Client();
        await using (client)
        {
            var error = Assert.ThrowsAsync<TargetInvocationException>(() => client.TransactAsync(input));
            Assert.That(error!.InnerException, Is.TypeOf<RpcException>());
        }
        Assert.ThrowsAsync<ObjectDisposedException>(() => client.TransactAsync(input));
    }

    [Test]
    public async Task TransactAsync_MissingAsyncOverloadDoesNotDisableSynchronousCalls()
    {
        await using var client = Client("Legacy");
        var input = new Data<object> { Body = new StringValue() };
        Assert.ThrowsAsync<NotSupportedException>(() => client.TransactAsync(input));
        Assert.That(client.Transact(input).Item2?.Body, Is.SameAs(input.Body));
    }
}

// Generated unary clients expose both the metadata and CallOptions overloads.
public static class AsyncFixture
{
    public sealed class AsyncFixtureClient : ClientBase<AsyncFixtureClient>
    {
        public AsyncFixtureClient(Channel channel) : base(channel) { }
        private AsyncFixtureClient(ClientBaseConfiguration config) : base(config) { }
        protected override AsyncFixtureClient NewInstance(ClientBaseConfiguration config) => new(config);

        public StringValue Legacy(StringValue input, CallOptions options) => input;
        public Int32Value Echo(StringValue input, CallOptions options) =>
            throw new InvalidOperationException("Blocking call");
        public AsyncUnaryCall<Int32Value> EchoAsync(StringValue input, Metadata metadata) =>
            throw new InvalidOperationException("Wrong overload");

        public AsyncUnaryCall<Int32Value> EchoAsync(StringValue input, CallOptions options)
        {
            if (options.Deadline == null)
                throw new InvalidOperationException("Deadline is required");
            if (input.Value == "immediate")
                throw new RpcException(new Status(StatusCode.DeadlineExceeded, "timeout"));

            async Task<Int32Value> Respond()
            {
                await Task.Yield();
                return input.Value switch
                {
                    "deadline" => throw new RpcException(new Status(StatusCode.DeadlineExceeded, "timeout")),
                    "fault" => throw new RpcException(new Status(StatusCode.Internal, "error")),
                    _ => new Int32Value { Value = input.Value.Length }
                };
            }

            return new AsyncUnaryCall<Int32Value>(Respond(), Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => new Metadata(), () => { });
        }
    }
}
