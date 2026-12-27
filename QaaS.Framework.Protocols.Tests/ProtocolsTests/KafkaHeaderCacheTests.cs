using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Kafka;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class KafkaHeaderCacheTests
{
    [TestCase("")]
    [TestCase("plain")]
    [TestCase("שלום")]
    [TestCase("🎉")]
    public void ConfiguredHeaders_OnlyReuseAnIdleUnchangedSnapshot(string value)
    {
        var cache = new KafkaHeaderCache();
        var headers = new Dictionary<string, object?> { ["trace"] = value };
        var original = cache.Take(headers);
        cache.Return(original);
        Assert.That(new KafkaHeaderCache().Take(headers), Is.Not.SameAs(original));
        var current = cache.Take(headers);
        Assert.That(current, Is.SameAs(original));

        // A concurrent send or an exception can expose a still active array.
        var concurrent = cache.Take(headers);
        Assert.That(concurrent, Is.Not.SameAs(current));
        current.Encoded.Remove("trace");
        cache.Return(concurrent);
        var fresh = cache.Take(headers);
        Assert.That(fresh.Encoded.GetLastBytes("trace"), Is.EqualTo(Encoding.UTF8.GetBytes(value)));
    }

    [Test]
    public void ConfiguredHeaders_RespectSameSizeEditsOrderRemovalAndErrors()
    {
        var cache = new KafkaHeaderCache();
        var headers = new Dictionary<string, object?> { ["a"] = "A", ["b"] = "B" };

        Headers Read()
        {
            var snapshot = cache.Take(headers);
            cache.Return(snapshot);
            return snapshot.Encoded;
        }

        var first = Read();
        headers["b"] = "C";
        Assert.That(Read().GetLastBytes("b"), Is.EqualTo("C"u8.ToArray()));
        Assert.That(first.GetLastBytes("b"), Is.EqualTo("B"u8.ToArray()));
        headers.Clear();
        headers.Add("b", "C");
        headers.Add("a", "A");
        Assert.That(Read().Select(x => x.Key), Is.EqualTo(new[] { "b", "a" }));
        headers.Remove("a");
        Assert.That(Read().Count, Is.EqualTo(1));
        headers["b"] = null;
        Assert.Throws<ArgumentNullException>(() => Read());
        headers["b"] = 7;
        Assert.Throws<InvalidCastException>(() => Read());
        headers.Clear();
        Assert.That(Read().Count, Is.Zero);
    }

    [Test]
    public void InjectedProducer_CanRetainAndModifyHeadersWithoutAffectingOtherMessages()
    {
        var observed = new List<Headers>();
        var producer = new Mock<IProducer<byte[]?, byte[]?>>();
        producer.Setup(p => p.Produce(
                It.IsAny<TopicPartition>(),
                It.IsAny<Message<byte[]?, byte[]?>>(),
                It.IsAny<Action<DeliveryReport<byte[]?, byte[]?>>?>()
            ))
            .Callback<TopicPartition, Message<byte[]?, byte[]?>, Action<DeliveryReport<byte[]?, byte[]?>>?>(
                (_, message, _) => observed.Add(message.Headers)
            );
        using var sender = new KafkaTopicProtocol(
            new KafkaTopicSenderConfig
            {
                TopicName = "events",
                Headers = new Dictionary<string, object?> { ["event"] = "sent" },
            },
            NullLogger.Instance, producer.Object
        );

        var body = new Data<object> { Body = Array.Empty<byte>() };
        sender.Send(body);
        observed[0].GetLastBytes("event")[0] = 0;
        sender.Send(body);
        Assert.That(observed[1].GetLastBytes("event"), Is.EqualTo("sent"u8.ToArray()));
    }
}
