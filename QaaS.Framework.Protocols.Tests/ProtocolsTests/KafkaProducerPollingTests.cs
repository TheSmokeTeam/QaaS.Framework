using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Kafka;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;
using Producer = Confluent.Kafka.IProducer<byte[]?, byte[]?>;
using Report = Confluent.Kafka.DeliveryReport<byte[]?, byte[]?>;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class KafkaProducerPollingTests
{
    private static readonly Data<object> Payload = new() { Body = new byte[] { 1, 2, 3 } };

    private static KafkaTopicSenderConfig Config() => new()
    {
        TopicName = "items",
        HostNames = ["127.0.0.1:1"],
        MessageSendRetriesIntervalMs = 0,
        MessageSendMaxRetries = 2,
        SecurityProtocol = SecurityProtocol.Plaintext,
    };

    private static KafkaTopicProtocol Create(int interval, out Mock<Producer> producer)
    {
        var config = Config() with { ManualPollIntervalMessages = interval };
        producer = new Mock<Producer>();
        return new KafkaTopicProtocol(config, NullLogger.Instance, producer.Object);
    }

    [Test]
    public void Configuration_UsesBackgroundPollingByDefaultAndRejectsNegativeIntervals()
    {
        Assert.That(Config().ManualPollIntervalMessages, Is.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new KafkaTopicProtocol(Config() with { ManualPollIntervalMessages = -1 }, NullLogger.Instance));
    }

    [TestCase(0, 0)]
    [TestCase(1, 97)]
    [TestCase(4, 24)]
    [TestCase(128, 0)]
    public void Disconnect_FlushesEvenWithNoCompletedPollingInterval(int interval, int expected)
    {
        using var sender = Create(interval, out var producer);
        Parallel.For(0, 97, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ => sender.Send(Payload));
        sender.Disconnect();
        producer.Verify(p => p.Poll(TimeSpan.Zero), Times.Exactly(expected));
        producer.Verify(p => p.Flush(It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(producer.Invocations.Count(call => call.Method.Name == nameof(Producer.Produce)), Is.EqualTo(97));
    }

    [Test]
    public void PollFailure_DoesNotRepeatAnAcceptedSend()
    {
        using var sender = Create(1, out var producer);
        var error = new KafkaException(new Error(ErrorCode.Local_Fail));
        producer.Setup(p => p.Poll(TimeSpan.Zero)).Throws(error);
        Assert.That(Assert.Throws<KafkaException>(() => sender.Send(Payload)), Is.SameAs(error));
        Assert.That(producer.Invocations.Count(call => call.Method.Name == nameof(Producer.Produce)), Is.EqualTo(1));
    }

    [TestCase(0)]
    [TestCase(32)]
    public void QueueFull_PreservesTheRetryLimitAndPollsBeforeRetryOnlyInManualMode(int interval)
    {
        using var sender = Create(interval, out var producer);
        var count = 0;
        producer.Setup(p => p.Produce(It.IsAny<TopicPartition>(), It.IsAny<Message<byte[]?, byte[]?>>(),
            It.IsAny<Action<Report>?>())).Callback(() =>
        {
            if (++count == 1)
                throw new KafkaException(new Error(ErrorCode.Local_QueueFull));
        });

        var ack = sender.Send(Payload);
        Assert.That(ack.Body, Is.SameAs(Payload.Body));
        Assert.That(count, Is.EqualTo(2));
        producer.Verify(p => p.Poll(TimeSpan.Zero), interval == 0 ? Times.Never() : Times.Once());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Producer_CopiesNoOptionalFieldsIntoDeliveryReports(bool enabled)
    {
        var config = Config() with { ReportDeliveryErrors = enabled, Acks = Acks.All, EnableIdempotence = true };
        var native = KafkaTopicProtocol.CreateProducerConfig(config);
        Assert.Multiple(() =>
        {
            Assert.That(native.EnableDeliveryReports, Is.EqualTo(enabled));
            Assert.That(native.DeliveryReportFields, Is.EqualTo("none"));
            Assert.That(native.Acks, Is.EqualTo(Acks.All));
            Assert.That(native.EnableIdempotence, Is.True);
        });
    }

    [TestCase(0)]
    [TestCase(2)]
    public void ErrorOnlyReport_PropagatesFirstFailureToSendAndDisconnect(int interval)
    {
        var config = Config() with { ReportDeliveryErrors = true, ManualPollIntervalMessages = interval };
        var producer = new Mock<Producer>();
        Action<Report>? notify = null;
        producer.Setup(p => p.Produce(It.IsAny<TopicPartition>(), It.IsAny<Message<byte[]?, byte[]?>>(),
            It.IsAny<Action<Report>?>())).Callback<TopicPartition, Message<byte[]?, byte[]?>, Action<Report>?>(
            (_, _, callback) => notify = callback);
        using var protocol = new KafkaTopicProtocol(config, NullLogger.Instance, producer.Object);
        protocol.Send(Payload);

        Assert.That(notify, Is.Not.Null);
        notify!(new Report { Error = new Error(ErrorCode.NoError) });
        protocol.Send(Payload);
        notify(new Report { Error = new Error(ErrorCode.Local_MsgTimedOut) });
        notify(new Report { Error = new Error(ErrorCode.Local_Transport) });

        var failure = Assert.Throws<KafkaException>(() => protocol.Send(Payload));
        Assert.That(failure!.Error.Code, Is.EqualTo(ErrorCode.Local_MsgTimedOut));
        Assert.That(Assert.Throws<KafkaException>(protocol.Disconnect), Is.SameAs(failure));
        producer.Verify(p => p.Flush(It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(producer.Invocations.Count(i => i.Method.Name == nameof(Producer.Produce)), Is.EqualTo(2));
    }
}
