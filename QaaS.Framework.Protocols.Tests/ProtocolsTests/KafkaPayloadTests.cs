using System.Reflection;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Kafka;
using QaaS.Framework.Protocols.ConfigurationObjects.RabbitMq;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using RabbitMQ.Client;
using Headers = Confluent.Kafka.Headers;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class KafkaPayloadTests
{
    private static KafkaTopicProtocol KafkaReader(
        Headers? headers,
        out Mock<IConsumer<byte[]?, byte[]?>> consumer,
        out ConsumeResult<byte[]?, byte[]?> record
    )
    {
        consumer = new Mock<IConsumer<byte[]?, byte[]?>>();
        var reader = new KafkaTopicProtocol(
            new KafkaTopicReaderConfig
            {
                TopicName = "events",
                GroupId = "qaas",
                HostNames = ["127.0.0.1:1"],
                SecurityProtocol = SecurityProtocol.Plaintext,
            },
            NullLogger.Instance, consumer.Object
        );
        record = new ConsumeResult<byte[]?, byte[]?>
        {
            TopicPartitionOffset = new TopicPartitionOffset("events", 0, 7),
            Message = new Message<byte[]?, byte[]?>
            {
                Value = [3, 5, 8],
                Key = [1],
                Headers = headers,
                Timestamp = new Timestamp(DateTime.UtcNow),
            },
        };
        consumer.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(record);
        return reader;
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(4)]
    [TestCase(24)]
    public void Read_PreservesKafkaHeaderOrderAndLastValue(int count)
    {
        var headers = new Headers();
        for (int i = 0; i < count; ++i)
            headers.Add($"k{i}", [(byte)('a' + i)]);
        if (count >= 4)
        {
            headers.Add("K0", "upper"u8.ToArray());
            headers.Add("k0", null);
            headers.Add("k0", "אחרון"u8.ToArray());
        }
        using var reader = KafkaReader(headers, out var consumer, out var record);
        var observed = reader.Read(TimeSpan.FromMilliseconds(1))!;
        var actual = observed.MetaData!.Kafka!;
        var expected = headers
            .GroupBy(h => h.Key)
            .ToDictionary(
                g => g.Key,
                g => System.Text.Encoding.UTF8.GetString(g.Last().GetValueBytes())
            );
        Assert.That(actual.Headers!.Keys, Is.EqualTo(expected.Keys));
        Assert.That(actual.Headers.Values, Is.EqualTo(expected.Values));
        Assert.That(observed.Body, Is.SameAs(record.Message.Value));
        Assert.That(actual.MessageKey, Is.SameAs(record.Message.Key));
        Assert.That(observed.Timestamp, Is.EqualTo(record.Message.Timestamp.UtcDateTime));
        consumer.Verify(x => x.Commit(record), Times.Once);
    }

    [Test]
    public void Read_KafkaMissingHeaders_StayNull()
    {
        using var reader = KafkaReader(null, out var consumer, out var record);
        Assert.That(reader.Read(TimeSpan.Zero)!.MetaData!.Kafka!.Headers, Is.Null);
        consumer.Verify(x => x.Commit(record), Times.Once);
    }

    [Test]
    public void Read_KafkaNullLastHeader_DoesNotCommitWhenDecodingThrows()
    {
        var headers = new Headers();
        headers.Add("a", "old"u8.ToArray());
        headers.Add("a", null);
        using var reader = KafkaReader(headers, out var consumer, out var record);
        var error = Assert.Throws<ArgumentNullException>(() => reader.Read(TimeSpan.Zero));
        Assert.That(error!.ParamName, Is.EqualTo("bytes"));
        consumer.Verify(x => x.Commit(record), Times.Never);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(255)]
    [TestCase(256)]
    [TestCase(257)]
    [TestCase(65536)]
    [TestCase(65537)]
    public void Read_KafkaBinaryHeaders_KeepUtf8ReplacementAndLastValue(int length)
    {
        var original = new byte[length];
        new Random(747).NextBytes(original);
        var bytes = original.ToArray();
        var headers = new Headers
        {
            { "payload", null },
            { "label", "payment/שלום/🌍"u8.ToArray() },
            { "payload", bytes },
            { "suffix", [0x41, 0xf0, 0x9f] },
        };
        using var reader = KafkaReader(headers, out var consumer, out var record);

        var metadata = reader.Read(TimeSpan.Zero)!.MetaData!.Kafka!.Headers!;

        Assert.That(metadata.Keys, Is.EqualTo(new[] { "payload", "label", "suffix" }));
        Assert.That(metadata["payload"], Is.EqualTo(System.Text.Encoding.UTF8.GetString(original)));
        Assert.That(metadata["label"], Is.EqualTo("payment/שלום/🌍"));
        Assert.That(metadata["suffix"], Is.EqualTo("A\uFFFD"));
        Assert.That(bytes, Is.EqualTo(original));
        consumer.Verify(x => x.Commit(record), Times.Once);
    }

    [Test]
    public void Send_KafkaDefaultTopicAndMutableHeaders_DoNotLeakAcrossOverrides()
    {
        var defaults = new Dictionary<string, object?> { ["k"] = "v1" };
        var producer = new Mock<IProducer<byte[]?, byte[]?>>();
        using var sender = new KafkaTopicProtocol(
            new KafkaTopicSenderConfig
            {
                TopicName = "default",
                Partition = 2,
                Headers = defaults,
                HostNames = ["127.0.0.1:1"],
                SecurityProtocol = SecurityProtocol.Plaintext,
            },
            NullLogger.Instance, producer.Object
        );
        var data = new Data<object> { Body = new byte[] { 1, 2 } };
        sender.Send(data);
        defaults["k"] = "v2";
        sender.Send(
            data with
            {
                MetaData = new MetaData
                {
                    Kafka = new Kafka
                    {
                        TopicName = "other",
                        Headers = new Dictionary<string, object?>(),
                    },
                },
            }
        );
        sender.Send(data);
        Assert.Throws<InvalidCastException>(() => sender.Send(data with { Body = 42 }));
        var calls = producer.Invocations.Where(x => x.Method.Name == "Produce").ToArray();
        Assert.That(
            calls.Select(i => (TopicPartition)i.Arguments[0]),
            Is.EqualTo(
                new TopicPartition[] { new("default", 2), new("other", 2), new("default", 2) }
            )
        );
        var messages = calls.Select(i => (Message<byte[]?, byte[]?>)i.Arguments[1]).ToList();
        Assert.That(messages[0].Headers.GetLastBytes("k"), Is.EqualTo("v1"u8.ToArray()));
        Assert.That(messages[1].Headers.Count, Is.Zero);
        Assert.That(messages[2].Headers.GetLastBytes("k"), Is.EqualTo("v2"u8.ToArray()));
        Assert.That(messages[2].Value, Is.SameAs(data.Body));
    }

    [Test]
    public void Read_OneNonAsciiHeader_EachResultOwnsItsDictionary()
    {
        var headers = new Headers { { "key", "שלום"u8.ToArray() } };
        using var reader = KafkaReader(headers, out _, out _);

        var initial = reader.Read(TimeSpan.Zero)!.MetaData!.Kafka!.Headers!;
        initial["key"] = "changed";

        var next = reader.Read(TimeSpan.Zero)!.MetaData!.Kafka!.Headers!;
        Assert.That(next["key"], Is.EqualTo("שלום"));
        Assert.That(next, Is.Not.SameAs(initial));
    }
}
