using System.Threading.Tasks.Sources;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.RabbitMq;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.Protocols.Protocols.Factories;
using QaaS.Framework.SDK.Session.DataObjects;
using RabbitMQ.Client;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class RabbitThroughputTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void Disconnect_ClosesConnectionWhenSubscriptionCleanupFails(bool failChannelClose)
    {
        var connection = new Mock<IConnection>();
        var (factory, channel) = Connection(connection);
        CaptureSubscription(channel);
        if (failChannelClose)
            channel
                .Setup(x =>
                    x.CloseAsync(
                        It.IsAny<ushort>(),
                        It.IsAny<string>(),
                        It.IsAny<bool>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ThrowsAsync(new IOException("Channel close failed"));
        else
            channel
                .Setup(x =>
                    x.BasicCancelAsync(
                        "subscription",
                        It.IsAny<bool>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ThrowsAsync(new IOException("Subscription cancellation failed"));
        using var protocol = new RabbitMqProtocol(
            new RabbitMqReaderConfig
            {
                Host = "localhost",
                QueueName = "queue",
                UseSubscription = true,
            },
            NullLogger.Instance,
            factory.Object
        );
        protocol.Connect();
        Assert.Throws<IOException>(() => protocol.Disconnect());
        channel.Verify(
            x =>
                x.CloseAsync(
                    It.IsAny<ushort>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
        connection.Verify(
            x =>
                x.CloseAsync(
                    It.IsAny<ushort>(),
                    It.IsAny<string>(),
                    It.IsAny<TimeSpan>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
    }

    [Test]
    public void Polling_PropagatesRpcCancellationAfterTheReadDeadline()
    {
        var (factory, channel) = Connection();
        channel
            .Setup(x => x.BasicGetAsync("queue", true, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Delay(100);
                throw new OperationCanceledException("RPC continuation timed out");
            });
        using var protocol = new RabbitMqProtocol(
            new RabbitMqReaderConfig { Host = "localhost", QueueName = "queue" },
            NullLogger.Instance,
            factory.Object
        );
        protocol.Connect();
        Assert.Throws<OperationCanceledException>(() =>
            protocol.Read(TimeSpan.FromMilliseconds(50))
        );
    }

    [Test]
    public async Task Subscription_CompletesAcknowledgementAfterTheReadDeadline()
    {
        var (factory, channel) = Connection();
        var consumer = CaptureSubscription(channel);
        channel
            .Setup(x => x.BasicAckAsync(42, false, It.IsAny<CancellationToken>()))
            .Returns(
                (ulong _, bool _, CancellationToken token) => new ValueTask(Task.Delay(100, token))
            );
        using var protocol = new RabbitMqProtocol(
            new RabbitMqReaderConfig
            {
                Host = "localhost",
                QueueName = "queue",
                UseSubscription = true,
            },
            NullLogger.Instance,
            factory.Object
        );
        protocol.Connect();
        await consumer()!
            .HandleBasicDeliverAsync(
                "subscription",
                42,
                false,
                "",
                "queue",
                new BasicProperties(),
                new byte[] { 7 },
                default
            );
        Assert.That(
            protocol.Read(TimeSpan.FromMilliseconds(50))?.Body,
            Is.EqualTo(new byte[] { 7 })
        );
    }

    [Test]
    public async Task Subscription_BrokerCancellationFailsTheRead()
    {
        var (factory, channel) = Connection();
        var consumer = CaptureSubscription(channel);
        using var protocol = new RabbitMqProtocol(
            new RabbitMqReaderConfig
            {
                Host = "localhost",
                QueueName = "queue",
                UseSubscription = true,
            },
            NullLogger.Instance,
            factory.Object
        );
        protocol.Connect();
        await consumer()!.HandleBasicCancelAsync("subscription", default);
        var error = Assert.Throws<System.Threading.Channels.ChannelClosedException>(() =>
            protocol.Read(TimeSpan.FromMilliseconds(100))
        );
        Assert.That(error!.InnerException, Is.TypeOf<IOException>());
    }

    private static Func<IAsyncBasicConsumer?> CaptureSubscription(Mock<IChannel> channel)
    {
        IAsyncBasicConsumer? consumer = null;
        channel
            .Setup(x =>
                x.BasicConsumeAsync(
                    It.IsAny<string>(),
                    false,
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<IDictionary<string, object?>?>(),
                    It.IsAny<IAsyncBasicConsumer>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Callback<
                string,
                bool,
                string,
                bool,
                bool,
                IDictionary<string, object?>?,
                IAsyncBasicConsumer,
                CancellationToken
            >((_, _, _, _, _, _, value, _) => consumer = value)
            .ReturnsAsync("subscription");
        return () => consumer;
    }

    private static (Mock<IConnectionFactory> Factory, Mock<IChannel> Channel) Connection(
        Mock<IConnection>? connection = null
    )
    {
        var channel = new Mock<IChannel>();
        channel
            .Setup(x =>
                x.QueueDeclareAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<IDictionary<string, object?>?>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(new QueueDeclareOk("queue", 0, 0));
        connection ??= new Mock<IConnection>();
        connection
            .Setup(x =>
                x.CreateChannelAsync(
                    It.IsAny<CreateChannelOptions?>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(channel.Object);
        var factory = new Mock<IConnectionFactory>();
        factory
            .Setup(x => x.CreateConnectionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(connection.Object);
        return (factory, channel);
    }

    [Test]
    public void Factory_RequiresConfirmsForChunkPublishing()
    {
        var settings = new RabbitMqSenderConfig { Host = "localhost", QueueName = "queue" };
        Assert.Throws<InvalidOperationException>(() =>
            SenderFactory.CreateSender(true, settings, NullLogger.Instance, null)
        );

        settings.PublisherConfirms = true;
        var (single, batch) = SenderFactory.CreateSender(true, settings, NullLogger.Instance, null);
        using var owned = batch as IDisposable;
        Assert.That(single, Is.Null);
        Assert.That(batch, Is.InstanceOf<RabbitMqProtocol>());
        var (ordinary, chunk) = SenderFactory.CreateSender(false, settings, NullLogger.Instance, null);
        using var owner = ordinary as IDisposable;
        Assert.That(ordinary, Is.InstanceOf<RabbitMqProtocol>());
        Assert.That(chunk, Is.Null);
    }

    [Test]
    public void Chunk_RejectsUnconfirmedPublicationBeforeOpeningTheConnection()
    {
        var (factory, channel) = Connection();
        using var sender = new RabbitMqProtocol(
            new RabbitMqSenderConfig { QueueName = "events" }, NullLogger.Instance, factory.Object);

        var error = Assert.Throws<InvalidOperationException>(() => sender.SendChunk([]).ToArray());

        Assert.That(error!.Message, Does.Contain("PublisherConfirms"));
        factory.Verify(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Never);
        channel.VerifyNoOtherCalls();
    }

    [Test]
    public void Chunk_ReturnsTheLeasedChannelAfterANegativeConfirmationWithoutReplayingTheChunk()
    {
        var connection = new Mock<IConnection>();
        var (factory, channel) = Connection(connection);
        var writes = 0;
        SetPublish(channel, () => ++writes == 2
            ? ValueTask.FromException(new IOException("rejected"))
            : ValueTask.CompletedTask);
        using var sender = new RabbitMqProtocol(
            new RabbitMqSenderConfig
            {
                Host = "localhost", QueueName = "events", AppId = "orders",
                PublisherConfirms = true, PublisherChannelCount = 2
            },
            NullLogger.Instance, factory.Object);
        sender.Connect();
        var rows = Enumerable.Range(0, 4).Select(i => new Data<object> { Body = new[] { (byte)i } }).ToArray();

        Assert.Throws<IOException>(() => sender.SendChunk(rows).ToArray());
        Assert.That(writes, Is.EqualTo(2));
        var receipts = sender.SendChunk(rows[2..]).ToArray();

        Assert.That(writes, Is.EqualTo(4));
        Assert.That(receipts.Select(item => item.Body), Is.EqualTo(rows[2..].Select(item => item.Body)));
        Assert.That(receipts.All(item => item.Timestamp.HasValue), Is.True);
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        sender.Disconnect();
    }

    private static RabbitMqProtocol Confirmed(IConnectionFactory factory) =>
        new(
            new RabbitMqSenderConfig
            {
                Host = "localhost",
                QueueName = "queue",
                PublisherConfirms = true,
                AppId = "orders",
            },
            NullLogger.Instance,
            factory
        );

    [TestCase(true)]
    [TestCase(false)]
    public async Task Chunk_ObservesEveryConfirmationAndReturnsReceiptsInInputOrder(bool fail)
    {
        var (factory, channel) = Connection();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("returned");
        var writes = new List<int>();
        channel.Setup(c => c.BasicPublishAsync(
            "", "queue", true, It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()
        )).Returns((string _, string _, bool _, BasicProperties _, ReadOnlyMemory<byte> body, CancellationToken _) =>
        {
            int id = body.Span[0];
            writes.Add(id);
            if (id == 0)
                return new ValueTask(first.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            if (id == 2)
            {
                started.SetResult();
                if (fail)
                    return ValueTask.FromException(failure);
            }
            return ValueTask.CompletedTask;
        });
        using var sender = Confirmed(factory.Object);
        sender.Connect();
        var chunk = (IChunkSender)sender;
        Data<object>[] data = [new() { Body = new byte[] { 0 } }, new() { Body = new byte[] { 1 } }, new() { Body = new byte[] { 2 } }];
        var pending = Task.Run(() => chunk.SendChunk(data).ToArray());
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.That(pending.IsCompleted, Is.False, "The first confirmation is still pending.");
        }
        finally
        {
            first.TrySetResult();
        }
        if (fail)
            Assert.That(Assert.ThrowsAsync<IOException>(async () => await pending), Is.SameAs(failure));
        else
        {
            var receipts = await pending;
            Assert.That(receipts.Select(row => row.Body), Is.EqualTo(data.Select(row => row.Body)));
            Assert.That(receipts.All(row => row.Timestamp.HasValue), Is.True);
        }
        Assert.That(writes, Is.EqualTo(new[] { 0, 1, 2 }));
        sender.Disconnect();
    }

    [Test]
    public void Chunk_DrainsAlreadyIssuedPublishesOnSerializationFailureAndStopsEnqueuing()
    {
        var (factory, channel) = Connection();
        channel.Setup(c => c.BasicPublishAsync(
            "", "queue", true, It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()
        )).Returns(() => new PendingWrite(false).Operation);
        using var sender = Confirmed(factory.Object);
        sender.Connect();
        var chunk = (IChunkSender)sender;
        var good = new Data<object> { Body = new byte[] { 7 } };
        Assert.Throws<InvalidCastException>(() => chunk.SendChunk([good, good with { Body = "invalid" }, good]).ToArray());
        Assert.That(chunk.SendChunk([good]).Single().Body, Is.SameAs(good.Body));
        Assert.That(channel.Invocations.Count(call => call.Method.Name == "BasicPublishAsync"), Is.EqualTo(2));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(127)]
    [TestCase(128)]
    [TestCase(129)]
    [TestCase(257)]
    public void Chunk_FlushesTheLastPartialWindowAndKeepsItsMetadata(int count)
    {
        var (factory, channel) = Connection();
        using var sender = Confirmed(factory.Object);
        sender.Connect();
        var chunk = (IChunkSender)sender;
        var input = Enumerable.Range(0, count).Select(i => new Data<object>
        {
            Body = BitConverter.GetBytes(i),
            MetaData = new MetaData { RabbitMq = new RabbitMq { MessageId = i.ToString() } },
        }).ToArray();
        var receipts = chunk.SendChunk(input).ToArray();
        Assert.That(receipts.Select(row => row.MetaData), Is.EqualTo(input.Select(row => row.MetaData)));
        Assert.That(channel.Invocations.Count(call => call.Method.Name == "BasicPublishAsync"), Is.EqualTo(count));
    }

    [TestCase(true, 3)]
    [TestCase(false, 1)]
    public void TopologyValidation_DefaultPerSend_OptInOnce(bool everyOperation, int checks)
    {
        var (factory, channel) = Connection();
        using var protocol = new RabbitMqProtocol(
            new RabbitMqSenderConfig
            {
                Host = "localhost",
                ExchangeName = "events",
                ValidateTopologyOnEveryOperation = everyOperation,
            },
            NullLogger.Instance,
            factory.Object
        );
        protocol.Connect();
        for (var i = 0; i < 3; i++)
            protocol.Send(new Data<object> { Body = new byte[] { 1 } });
        channel.Verify(
            x => x.ExchangeDeclarePassiveAsync("events", It.IsAny<CancellationToken>()),
            Times.Exactly(checks)
        );
    }

    [Test]
    public async Task Subscription_CopiesPayload_AcknowledgesOnlyWhenRead_AndCancelsOnDisconnect()
    {
        var (factory, channel) = Connection();
        IAsyncBasicConsumer? consumer = null;
        channel
            .Setup(x =>
                x.BasicConsumeAsync(
                    It.IsAny<string>(),
                    false,
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<IDictionary<string, object?>?>(),
                    It.IsAny<IAsyncBasicConsumer>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Callback<
                string,
                bool,
                string,
                bool,
                bool,
                IDictionary<string, object?>?,
                IAsyncBasicConsumer,
                CancellationToken
            >((_, _, _, _, _, _, value, _) => consumer = value)
            .ReturnsAsync("subscription");
        using var protocol = new RabbitMqProtocol(
            new RabbitMqReaderConfig
            {
                Host = "localhost",
                QueueName = "queue",
                UseSubscription = true,
                PrefetchCount = 2,
            },
            NullLogger.Instance,
            factory.Object
        );
        protocol.Connect();
        var bytes = new byte[] { 7, 8 };
        await consumer!.HandleBasicDeliverAsync(
            "subscription",
            42,
            false,
            "",
            "queue",
            new BasicProperties(),
            bytes,
            default
        );
        bytes[0] = 99;
        channel.Verify(
            x =>
                x.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
        var result = protocol.Read(TimeSpan.FromSeconds(1));
        Assert.That(result!.Body, Is.EqualTo(new byte[] { 7, 8 }));
        channel.Verify(x => x.BasicAckAsync(42, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(
            x => x.BasicQosAsync(0, 2, false, It.IsAny<CancellationToken>()),
            Times.Once
        );
        channel.Verify(
            x =>
                x.BasicGetAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Never
        );
        protocol.Disconnect();
        channel.Verify(
            x =>
                x.BasicCancelAsync("subscription", It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    // Simulates a channel using a pooled async operation. Calling GetResult directly
    // while the source is pending fails. Registering a continuation completes it.
    private sealed class PendingWrite(bool fail) : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _state = new() { RunContinuationsAsynchronously = true };

        public ValueTask Operation => new(this, _state.Version);

        public ValueTaskSourceStatus GetStatus(short token) => _state.GetStatus(token);

        public void GetResult(short token) => _state.GetResult(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _state.OnCompleted(continuation,state,token,flags);
            if (fail)
                _state.SetException(new IOException("Connection lost"));
            else
                _state.SetResult(true);
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Publish_IncompleteValueTask_ReportsTheActualResultOnce(bool fail, bool confirms)
    {
        var connection = new Mock<IConnection>();
        var (factory, channel) = Connection(connection);
        channel.Setup(c=>c.BasicPublishAsync(
                "", "events", true, It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(new PendingWrite(fail).Operation);
        using var sender = new RabbitMqProtocol(
            new RabbitMqSenderConfig { Host = "localhost", QueueName = "events", AppId = "publisher", PublisherConfirms = confirms },
            NullLogger.Instance, factory.Object);
        sender.Connect();
        connection.Verify(c => c.CreateChannelAsync(
            It.Is<CreateChannelOptions?>(options => confirms
                ? options != null && options.PublisherConfirmationsEnabled && options.PublisherConfirmationTrackingEnabled
                : options == null),
            It.IsAny<CancellationToken>()), Times.Once);

        var item = new Data<object> { Body = new byte[] {1,2,3} };
        if (fail)
            Assert.Throws<IOException>(() => sender.Send(item));
        else
            Assert.That(sender.Send(item).Body, Is.SameAs(item.Body));
        Assert.That(channel.Invocations.Count(call => call.Method.Name == "BasicPublishAsync"), Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Subscription_IncompleteAck_ReportsTheActualResultOnce(bool fail)
    {
        var (factory,channel) = Connection();
        var consumer = CaptureSubscription(channel);
        channel.Setup(c=>c.BasicAckAsync(17,false,It.IsAny<CancellationToken>()))
            .Returns(new PendingWrite(fail).Operation);
        using var reader = new RabbitMqProtocol(
            new RabbitMqReaderConfig { Host = "localhost", QueueName = "events", UseSubscription = true },
            NullLogger.Instance, factory.Object);
        reader.Connect();
        var body = new byte[] { 1,2,3 };
        var metadata = new BasicProperties { ContentType="text/csv", MessageId="event" };
        await consumer()!.HandleBasicDeliverAsync("subscription",17,false,"","events", metadata,body,default);
        body[0]=4;
        metadata.MessageId="changed";
        var timeout=TimeSpan.FromSeconds(1);
        Assert.Throws<ArgumentOutOfRangeException>(()=>reader.Read(TimeSpan.FromSeconds(-2)));

        if(fail)
            Assert.Throws<IOException>(()=>reader.Read(timeout));
        else
        {
            var item=reader.Read(timeout);
            Assert.That(item?.Body,Is.EqualTo(new byte[]{1,2,3}));
            Assert.That(item!.MetaData!.RabbitMq!.MessageId,Is.EqualTo("event"));
        }
        channel.Verify(c=>c.BasicAckAsync(17,false,It.IsAny<CancellationToken>()),Times.Once);
    }

    [TestCase(0)]
    [TestCase(65536)]
    public void ParallelPublisher_InvalidChannelLimitRejectedBeforeConnecting(int count)
    {
        var config = new RabbitMqSenderConfig { Host = "localhost", QueueName = "events", PublisherChannelCount = count };
        Assert.Throws<ArgumentOutOfRangeException>(() => new RabbitMqProtocol(config, NullLogger.Instance));
        Assert.That(new RabbitMqSenderConfig().PublisherChannelCount, Is.EqualTo(1));
    }

    [TestCase(2, (ushort)0, true)]
    [TestCase(8, (ushort)2, false)]
    public async Task ParallelPublisher_ExclusiveChannelsHoldUntilWriteCompletesAndReturnOnFailure(
        int limit, ushort negotiatedLimit, bool confirms)
    {
        var connection = new Mock<IConnection>();
        var (factory, first) = Connection(connection);
        connection.SetupGet(c => c.ChannelMax).Returns(negotiatedLimit);
        var second = new Mock<IChannel>();
        var channels = new Queue<IChannel>([first.Object, second.Object]);
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .Returns((CreateChannelOptions? options, CancellationToken _) =>
            {
                Assert.That(options?.PublisherConfirmationsEnabled ?? false, Is.EqualTo(confirms));
                Assert.That(options?.PublisherConfirmationTrackingEnabled ?? false, Is.EqualTo(confirms));
                return Task.FromResult(channels.Dequeue());
            });
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPublish(first, () =>
        {
            if (!entered.TrySetResult())
                throw new InvalidOperationException("Concurrent writes to the first channel");
            return new ValueTask(releaseFirst.Task);
        });
        var attempts = 0;
        SetPublish(second, () => ++attempts == 1
            ? ValueTask.FromException(new IOException("unroutable"))
            : ValueTask.CompletedTask);

        using var sender = new RabbitMqProtocol(
            new RabbitMqSenderConfig
            {
                Host = "localhost", AppId = "publish", QueueName = "events",
                PublisherChannelCount = limit, PublisherConfirms = confirms
            }, NullLogger.Instance, factory.Object);
        sender.Connect();
        Assert.That(channels, Has.Count.EqualTo(1), "Open extra channels only on contention");
        var data = new Data<object> { Body = new byte[] { 3 } };
        var timeout = TimeSpan.FromSeconds(5);
        var pending = Task.Run(() => sender.Send(data));
        try
        {
            await entered.Task.WaitAsync(timeout);
            var failure = Task.Run(() => sender.Send(data));
            Assert.ThrowsAsync<IOException>(async () => await failure.WaitAsync(timeout));
            var ok = await Task.Run(() => sender.Send(data)).WaitAsync(timeout);
            Assert.That(ok.Body, Is.SameAs(data.Body));
            Assert.That(attempts, Is.EqualTo(2));
            Assert.That(pending.IsCompleted, Is.False);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await pending.WaitAsync(timeout);
        }

        sender.Disconnect();
        second.Verify(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
        second.Verify(c => c.Dispose(), Times.Once);
        factory.Verify(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public void Connect_FirstPublisherChannelCanceled_PropagatesOnceAndDisposesConnection()
    {
        var connection = new Mock<IConnection>();
        var (factory, _) = Connection(connection);
        var failure = new TaskCanceledException("channel.open");
        connection.Setup(c => c.CreateChannelAsync(null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var sender = new RabbitMqProtocol(new RabbitMqSenderConfig
        {
            Host = "localhost",
            QueueName = "events"
        }, NullLogger.Instance, factory.Object);

        Assert.That(Assert.Throws<TaskCanceledException>(sender.Connect), Is.SameAs(failure));
        sender.Dispose();
        sender.Dispose();

        factory.Verify(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Once);
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        connection.Verify(c => c.Dispose(), Times.Once);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ParallelPublisher_SlowChannelOpenDoesNotBlockCompletedPublishes(bool openFails)
    {
        var connection = new Mock<IConnection>();
        var (factory, first) = Connection(connection);
        var second = new Mock<IChannel>();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var create = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    return Task.FromResult(first.Object);
                opening.TrySetResult();
                return create.Task;
            });
        SetPublish(first, () =>
        {
            entered.TrySetResult();
            return new ValueTask(releaseFirst.Task);
        });
        SetPublish(second, () => ValueTask.CompletedTask);
        using var sender = new RabbitMqProtocol(new RabbitMqSenderConfig
        {
            Host = "localhost", QueueName = "events", AppId = "flow", PublisherChannelCount = 2
        }, NullLogger.Instance, factory.Object);
        var timeout = TimeSpan.FromSeconds(5);
        sender.Connect();
        var row = new Data<object> { Body = new byte[] { 7 } };
        var active = Task.Run(() => sender.Send(row));
        Task<DetailedData<object>>? pending = null;
        try
        {
            await entered.Task.WaitAsync(timeout);
            pending = Task.Run(() => sender.Send(row));
            await opening.Task.WaitAsync(timeout);
            releaseFirst.TrySetResult();

            await active.WaitAsync(timeout);
            var reused = await Task.Run(() => sender.Send(row)).WaitAsync(timeout);
            Assert.That(reused.Body, Is.SameAs(row.Body));
            Assert.That(calls, Is.EqualTo(2));
            if (openFails)
            {
                create.SetException(new IOException("channel negotiation failed"));
                Assert.ThrowsAsync<IOException>(async () => await pending.WaitAsync(timeout));
            }
            else
            {
                create.SetResult(second.Object);
                await pending.WaitAsync(timeout);
            }
        }
        finally
        {
            releaseFirst.TrySetResult();
            create.TrySetResult(second.Object);
            await active.WaitAsync(timeout);
            if (pending is { IsCompleted: false })
                await pending.WaitAsync(timeout);
        }

        if (openFails)
            sender.Disconnect();
        else
        {
            second.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("additional close failed"));
            var error = Assert.Throws<AggregateException>(() => sender.Disconnect());
            Assert.That(error!.InnerException, Is.TypeOf<IOException>());
            second.Verify(c => c.Dispose(), Times.Once);
        }
        first.Verify(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
        connection.Verify(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<TimeSpan>(),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static void SetPublish(Mock<IChannel> channel, Func<ValueTask> write) =>
        channel.Setup(c => c.BasicPublishAsync("", "events", true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>())).Returns(write);

    [TestCase(false)]
    [TestCase(true)]
    public void SingleChannel_OnlyChunkPublishingCopiesTheHeaderDictionary(bool perMessage)
    {
        var (factory, channel) = Connection();
        var shared = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["request"] = "one"
        };
        var config = new RabbitMqSenderConfig
        {
            QueueName = "queue",
            PublisherConfirms = true,
            Headers = perMessage ? null : shared
        };
        using var sender = new RabbitMqProtocol(config, NullLogger.Instance, factory.Object);
        sender.Connect();
        var item = new Data<object>
        {
            Body = new byte[] { 7 },
            MetaData = perMessage ? new MetaData { RabbitMq = new RabbitMq { Headers = shared } } : null
        };

        sender.Send(item);
        sender.SendChunk([item]);
        sender.SendChunk([item, item]);
        var headers = channel.Invocations.Where(call => call.Method.Name == "BasicPublishAsync")
            .Select(call => ((BasicProperties)call.Arguments[3]).Headers!)
            .ToArray();

        Assert.That(headers, Has.Length.EqualTo(4));
        Assert.That(headers[0], Is.SameAs(shared));
        headers[0]["confirmation"] = 1L;
        Assert.That(shared["confirmation"], Is.EqualTo(1L));
        for (var i = 1; i < headers.Length; i++)
        {
            Assert.That(headers[i]["REQUEST"], Is.EqualTo("one"));
            Assert.That(headers[i].ContainsKey("confirmation"), Is.False);
            headers[i]["confirmation"] = i;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Publish_DriverHeadersArePrivateToOnePublish(bool perMessage)
    {
        var (factory, channel) = Connection();
        var shared = new Dictionary<string, object?> { ["business"] = "order" };
        var config = new RabbitMqSenderConfig
        {
            QueueName = "queue", PublisherConfirms = true, PublisherChannelCount = 2,
            Headers = perMessage ? null : shared
        };
        using var sender = new RabbitMqProtocol(config, NullLogger.Instance, factory.Object);
        sender.Connect();
        var item = new Data<object>
        {
            Body = new byte[] { 7 },
            MetaData = perMessage ? new MetaData { RabbitMq = new RabbitMq { Headers = shared } } : null
        };
        sender.Send(item);
        var first = (BasicProperties)channel.Invocations.Single(x => x.Method.Name == "BasicPublishAsync").Arguments[3];

        // The client injects publisher sequence numbers and activity context in place.
        first.Headers!["x-dotnet-pub-seq-no"] = 3L;
        shared["business"] = "receipt";
        sender.Send(item);
        var second = (BasicProperties)channel.Invocations.Last(x => x.Method.Name == "BasicPublishAsync").Arguments[3];

        Assert.That(shared.Keys, Is.EquivalentTo(new[] { "business" }));
        Assert.That(first.Headers!["business"], Is.EqualTo("order"));
        Assert.That(second.Headers, Is.EqualTo(shared));
        Assert.That(second.Headers, Is.Not.SameAs(first.Headers));
        sender.Disconnect();
    }

    [Test]
    public void Publish_WithSharedDefaults_UsesFreshPropertiesForEveryMessage()
    {
        var (factory,channel) = Connection();
        using var sender = new RabbitMqProtocol(
            new RabbitMqSenderConfig { Host="localhost", QueueName="queue", AppId="sender", Persistent=false },
            NullLogger.Instance, factory.Object);
        sender.Connect();
        var item = new Data<object> { Body = new byte[] { 7 } };
        sender.Send(item);
        var first=(BasicProperties)channel.Invocations.Single(x=>x.Method.Name=="BasicPublishAsync").Arguments[3];
        first.AppId="overwritten";

        sender.Send(item);
        var second=(BasicProperties)channel.Invocations.Last(x=>x.Method.Name=="BasicPublishAsync").Arguments[3];
        Assert.That(second.AppId,Is.EqualTo("sender"));
        Assert.That(second,Is.Not.SameAs(first));
    }

    [Test]
    public void Send_RabbitProperties_PreserveDefaultsWhitespaceAndOverrides()
    {
        var (factory,channel) = Connection();
        using var sender = new RabbitMqProtocol(
            new RabbitMqSenderConfig
            {
                QueueName = "q",
                AppId = "default",
                ContentType = "fallback",
                Persistent = true,
                Headers = new Dictionary<string, object?> { ["k"] = "v" },
            },
            NullLogger.Instance, factory.Object);
        sender.Connect();
        var props = new RabbitMq
        {
            RoutingKey = "route",
            AppId = " \t",
            ClusterId = "cluster",
            ContentEncoding = "utf-8",
            CorrelationId = "correlation",
            DeliveryMode = 1,
            Expiration = "150",
            MessageId = "id",
            Priority = 0,
            ReplyTo = "to",
            TimestampUnixTime = 0,
            Type = "type",
            UserId = "user",
        };
        sender.Send(
            new Data<object>
            {
                Body = new byte[] { 7 },
                MetaData = new MetaData { RabbitMq = props },
            }
        );
        sender.Send(new Data<object> { Body = Array.Empty<byte>() });
        Assert.Throws<InvalidCastException>(() => sender.Send(new Data<object> { Body = 42 }));
        var publishes = channel
            .Invocations.Where(x => x.Method.Name == "BasicPublishAsync")
            .ToList();
        Assert.That(publishes, Has.Count.EqualTo(2));
        var first = (BasicProperties)publishes[0].Arguments[3];
        var second = (BasicProperties)publishes[1].Arguments[3];
        Assert.That(publishes[0].Arguments[1], Is.EqualTo("route"));
        Assert.That(publishes[1].Arguments[1], Is.EqualTo("q"));
        Assert.That(first.AppId, Is.Null);
        Assert.That(first.ClusterId, Is.EqualTo("cluster"));
        Assert.That(first.ContentType, Is.EqualTo("fallback"));
        Assert.That(first.ContentEncoding, Is.EqualTo("utf-8"));
        Assert.That(first.CorrelationId, Is.EqualTo("correlation"));
        Assert.That(first.Expiration, Is.EqualTo("150"));
        Assert.That(first.MessageId, Is.EqualTo("id"));
        Assert.That(first.ReplyTo, Is.EqualTo("to"));
        Assert.That(first.Type, Is.EqualTo("type"));
        Assert.That(first.UserId, Is.EqualTo("user"));
        Assert.That(first.Persistent, Is.False);
        Assert.That(first.Priority, Is.Zero);
        Assert.That(first.Timestamp.UnixTime, Is.Zero);
        Assert.That(first.Headers!["k"], Is.EqualTo("v"));
        Assert.That(second.AppId, Is.EqualTo("default"));
        Assert.That(second.Persistent, Is.True);
        Assert.That(second, Is.Not.SameAs(first));
    }

    private static RabbitMqReaderConfig Batched(ushort batch = 3) =>
        new()
        {
            Host = "localhost",
            QueueName = "queue",
            UseSubscription = true,
            PrefetchCount = 4,
            AcknowledgementBatchSize = batch,
        };

    [TestCase(0, true)]
    [TestCase(5, true)]
    [TestCase(2, false)]
    public void Subscription_RejectsInvalidAcknowledgementWindow(int batch, bool subscribe)
    {
        Assert.That(new RabbitMqReaderConfig().AcknowledgementBatchSize, Is.EqualTo(1));
        var config = Batched((ushort)batch) with { UseSubscription = subscribe };
        Assert.Catch<ArgumentException>(() => new RabbitMqProtocol(config, NullLogger.Instance));
    }

    private static Task Deliver(IAsyncBasicConsumer consumer, ulong tag) =>
        consumer.HandleBasicDeliverAsync(
            "subscription", tag, false, "", "queue", new BasicProperties(), new byte[] { (byte)tag }, default
        );

    private static (ulong Tag, bool Multiple)[] Acknowledgements(Mock<IChannel> channel) =>
        channel.Invocations.Where(call => call.Method.Name == nameof(IChannel.BasicAckAsync))
            .Select(call => ((ulong)call.Arguments[0], (bool)call.Arguments[1]))
            .ToArray();

    [TestCase(false)]
    [TestCase(true)]
    public async Task Subscription_AcknowledgesOnlyReadMessagesAtBatchAndShutdown(bool disconnect)
    {
        var (factory, channel) = Connection();
        var consumer = CaptureSubscription(channel);
        using (var reader = new RabbitMqProtocol(Batched(), NullLogger.Instance, factory.Object))
        {
            reader.Connect();
            for (ulong tag = 51; tag <= 54; tag++)
                await Deliver(consumer()!, tag);
            var deadline = TimeSpan.FromSeconds(1);
            Assert.That(reader.Read(deadline)?.Body, Is.EqualTo(new byte[] { 51 }));
            Assert.That(reader.Read(deadline)?.Body, Is.EqualTo(new byte[] { 52 }));
            Assert.That(Acknowledgements(channel), Is.Empty);
            Assert.That(reader.Read(deadline)?.Body, Is.EqualTo(new byte[] { 53 }));
            Assert.That(Acknowledgements(channel), Is.EqualTo(new[] { (53UL, true) }));
            await Deliver(consumer()!, 55);
            Assert.That(reader.Read(deadline)?.Body, Is.EqualTo(new byte[] { 54 }));
            if (disconnect)
                reader.Disconnect();
        }
        Assert.That(Acknowledgements(channel), Is.EqualTo(new[] { (53UL, true), (54UL, false) }));
    }

    [Test]
    public async Task Subscription_IdleReadFlushesThePartialWindow()
    {
        var (factory, channel) = Connection();
        var consumer = CaptureSubscription(channel);
        using var reader = new RabbitMqProtocol(Batched(4), NullLogger.Instance, factory.Object);
        reader.Connect();
        await Deliver(consumer()!, 30);
        await Deliver(consumer()!, 31);
        Assert.That(reader.Read(TimeSpan.FromSeconds(1)), Is.Not.Null);
        Assert.That(reader.Read(TimeSpan.FromSeconds(1)), Is.Not.Null);
        Assert.That(Acknowledgements(channel), Is.Empty);
        Assert.That(reader.Read(TimeSpan.FromMilliseconds(10)), Is.Null);
        Assert.That(Acknowledgements(channel), Is.EqualTo(new[] { (31UL, true) }));
        reader.Disconnect();
        Assert.That(Acknowledgements(channel), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Subscription_FailedBatchDoesNotRetryOrAcknowledgeMoreDeliveries()
    {
        var (factory, channel) = Connection();
        var consumer = CaptureSubscription(channel);
        channel.Setup(c => c.BasicAckAsync(2, true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("deferred write failed"));
        using (var reader = new RabbitMqProtocol(Batched(2), NullLogger.Instance, factory.Object))
        {
            reader.Connect();
            for (ulong tag = 1; tag <= 3; tag++)
                await Deliver(consumer()!, tag);
            Assert.That(reader.Read(TimeSpan.FromSeconds(1)), Is.Not.Null);
            Assert.Throws<IOException>(() => reader.Read(TimeSpan.FromSeconds(1)));
            Assert.Throws<InvalidOperationException>(() => reader.Read(TimeSpan.FromSeconds(1)));
            reader.Disconnect();
        }
        Assert.That(Acknowledgements(channel), Is.EqualTo(new[] { (2UL, true) }));
    }

    [TestCase(1)]
    [TestCase(3)]
    public async Task Subscription_DisposeAfterDisconnectIsIdempotent(int batch)
    {
        var (factory, channel) = Connection();
        var consumer = CaptureSubscription(channel);
        var reader = new RabbitMqProtocol(Batched((ushort)batch), NullLogger.Instance, factory.Object);
        reader.Connect();
        await Deliver(consumer()!, 9);
        Assert.That(reader.Read(TimeSpan.FromSeconds(1)), Is.Not.Null);
        reader.Disconnect();
        reader.Dispose();
        reader.Dispose();
        Assert.That(Acknowledgements(channel), Is.EqualTo(new[] { (9UL, false) }));
        channel.Verify(c => c.Dispose(), Times.Once);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Subscription_ReportsPendingAckFailureAndCleansUp(bool dispose, bool closeFails)
    {
        var connection = new Mock<IConnection>();
        var (factory, channel) = Connection(connection);
        var consumer = CaptureSubscription(channel);
        var logger = new Mock<ILogger>();
        var failure = new IOException("partial batch failed");
        var channelError = new IOException("channel close failed");
        var connectionError = new IOException("connection close failed");
        channel.Setup(c => c.BasicAckAsync(3, false, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        if (closeFails && dispose)
        {
            channel.Setup(c => c.Dispose()).Throws(channelError);
            connection.Setup(c => c.Dispose()).Throws(connectionError);
        }
        else if (closeFails)
        {
            channel.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(channelError);
            connection.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<TimeSpan>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(connectionError);
        }

        using var reader = new RabbitMqProtocol(Batched(), logger.Object, factory.Object);
        reader.Connect();
        await Deliver(consumer()!, 3);
        Assert.That(reader.Read(TimeSpan.FromSeconds(1)), Is.Not.Null);

        TestDelegate cleanup = dispose ? reader.Dispose : reader.Disconnect;
        Assert.That(Assert.Throws<IOException>(cleanup), Is.SameAs(failure));
        var method = dispose ? nameof(IDisposable.Dispose) : nameof(IChannel.CloseAsync);
        Assert.That(channel.Invocations.Count(i => i.Method.Name == method), Is.EqualTo(1));
        Assert.That(connection.Invocations.Count(i => i.Method.Name == method), Is.EqualTo(1));
        Assert.That(Acknowledgements(channel), Is.EqualTo(new[] { (3UL, false) }));
        var warnings = logger.Invocations.Where(i =>
            i.Method.Name == nameof(ILogger.Log) && Equals(i.Arguments[0], LogLevel.Warning));
        Assert.That(warnings.Select(i => i.Arguments[3]),
            Is.EqualTo(closeFails ? new[] { channelError, connectionError } : Array.Empty<IOException>()));
    }
}
