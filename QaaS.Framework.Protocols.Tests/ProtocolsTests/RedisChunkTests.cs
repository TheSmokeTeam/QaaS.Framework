using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Redis;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using StackExchange.Redis;
using RedisSender = QaaS.Framework.Protocols.Protocols.RedisProtocol;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class RedisChunkTests
{
    private static Data<object> Row(string key, byte id) =>
        new()
        {
            Body = new[] { id },
            MetaData = new MetaData
            {
                Redis = new Redis
                {
                    Key = key,
                    HashField = "member",
                    SetScore = id + 0.5,
                    GeoLongitude = id,
                    GeoLatitude = -id,
                },
            },
        };

    private static RedisSender Sender(RedisSenderConfig settings, params Mock<ITransaction>[] attempts)
    {
        var db = new Mock<IDatabase>();
        var index = 0;
        db.Setup(x => x.CreateTransaction(It.IsAny<object?>())).Returns(() => attempts[index++].Object);
        return new RedisSender(settings, NullLogger.Instance, db.Object);
    }

    [TestCase(RedisDataType.ListLeftPush)]
    [TestCase(RedisDataType.ListRightPush)]
    public void CombineSameKeyWrites_PreservesPayloadOrderAndAcknowledgesEachRowOnRetry(RedisDataType type)
    {
        var settings = new RedisSenderConfig
        {
            RedisDataType = type, CombineSameKeyWrites = true, Retries = 2, RetryIntervalMs = 0,
        };
        var a = new Mock<ITransaction>();
        var b = new Mock<ITransaction>();
        a.Setup(t => t.ExecuteAsync(CommandFlags.None)).ReturnsAsync(false);
        b.Setup(t => t.ExecuteAsync(CommandFlags.None)).ReturnsAsync(true);
        Data<object>[] input = [Row("queue", 12), Row("queue", 7), Row("queue", 7)];

        var results = Sender(settings, a, b).SendChunk(input).ToArray();
        Assert.That(results.Select(item => item.Body), Is.EqualTo(input.Select(item => item.Body)));
        Assert.That(results.Select(item => item.MetaData), Is.EqualTo(input.Select(item => item.MetaData)));
        foreach (var transaction in new[] { a, b })
        {
            var invocation = transaction.Invocations.Single(call => call.Method.Name.EndsWith("PushAsync", StringComparison.Ordinal));
            Assert.That(invocation.Method.Name, Is.EqualTo(type + "Async"));
            Assert.That((RedisKey)invocation.Arguments[0], Is.EqualTo((RedisKey)"queue"));
            var values = (RedisValue[])invocation.Arguments[1];
            Assert.That(values.Select(v => ((byte[])v!)[0]), Is.EqualTo(new byte[] { 12, 7, 7 }));
        }
    }

    [TestCase(RedisDataType.SetAdd)]
    [TestCase(RedisDataType.HashSet)]
    [TestCase(RedisDataType.SortedSetAdd)]
    [TestCase(RedisDataType.GeoAdd)]
    public void CombineSameKeyWrites_KeepsMetadataAndDuplicatesInInputOrder(RedisDataType type)
    {
        var settings = new RedisSenderConfig { RedisDataType = type, CombineSameKeyWrites = true };
        var transaction = new Mock<ITransaction>();
        transaction.Setup(t => t.ExecuteAsync(CommandFlags.None)).ReturnsAsync(true);
        Data<object>[] input = [Row("k", 3), Row("k", 2), Row("k", 3)];

        var results = Sender(settings, transaction).SendChunk(input).ToArray();
        Assert.That(results.Select(row => row.Body), Is.EqualTo(input.Select(row => row.Body)));
        var call = transaction.Invocations.Single(op => op.Method.Name != nameof(ITransaction.ExecuteAsync));
        Assert.That(call.Method.Name, Is.EqualTo(type + "Async"));
        Assert.That((RedisKey)call.Arguments[0], Is.EqualTo((RedisKey)"k"));
        RedisValue[] values = input.Select(item => (RedisValue)(byte[])item.Body!).ToArray();
        var entries = (Array)call.Arguments[1];
        switch (type)
        {
            case RedisDataType.SetAdd:
                Assert.That(entries, Is.EqualTo(values));
                break;
            case RedisDataType.HashSet:
                Assert.That(entries, Is.EqualTo(values.Select(v => new HashEntry("member", v))));
                break;
            case RedisDataType.SortedSetAdd:
                Assert.That(entries, Is.EqualTo(values.Select(v => new SortedSetEntry(v, ((byte[])v!)[0] + 0.5))));
                break;
            case RedisDataType.GeoAdd:
                Assert.That(entries, Is.EqualTo(values.Select(v => new GeoEntry(((byte[])v!)[0], -((byte[])v!)[0], v))));
                break;
        }
    }

    [TestCase(RedisDataType.GeoAdd, CommandFlags.None)]
    [TestCase(RedisDataType.SortedSetAdd, CommandFlags.None)]
    [TestCase(RedisDataType.SetString, CommandFlags.None)]
    [TestCase(RedisDataType.ListLeftPush, CommandFlags.NoRedirect)]
    [TestCase(RedisDataType.SetAdd, CommandFlags.FireAndForget)]
    public void UnsupportedWritesAndInvalidNumbers_KeepSeparateCommands(RedisDataType type, CommandFlags flags)
    {
        var settings = new RedisSenderConfig
        {
            RedisDataType = type, CommandFlags = flags, CombineSameKeyWrites = true
        };
        var transaction = new Mock<ITransaction>();
        transaction.Setup(t => t.ExecuteAsync(CommandFlags.None)).ReturnsAsync(true);
        var invalid = Row("k", 7) with
        {
            MetaData = new MetaData { Redis = new Redis
            {
                Key = "k", GeoLongitude = 179, GeoLatitude = 86, SetScore = double.NaN
            } }
        };

        Sender(settings, transaction).SendChunk([Row("k", 1), invalid]).ToArray();
        Assert.That(transaction.Invocations.Count(op => op.Method.Name != nameof(ITransaction.ExecuteAsync)), Is.EqualTo(2));
    }

    [TestCase(RedisDataType.HashSet, "Hash field missing")]
    [TestCase(RedisDataType.SortedSetAdd, "Set score missing")]
    [TestCase(RedisDataType.GeoAdd, "Geo longitude missing")]
    public void IncompleteMetadata_StillRejectsChunkBeforeExecute(RedisDataType type, string reason)
    {
        var settings = new RedisSenderConfig { RedisDataType = type, CombineSameKeyWrites = true };
        var transaction = new Mock<ITransaction>();
        var invalid = Row("k", 7) with { MetaData = new MetaData { Redis = new Redis { Key = "k" } } };
        var sender = Sender(settings, transaction);
        var error = Assert.Throws<ArgumentException>(() => sender.SendChunk([Row("k", 1), invalid]));
        Assert.That(error!.Message, Does.StartWith(reason));
        transaction.Verify(t => t.ExecuteAsync(It.IsAny<CommandFlags>()), Times.Never);
    }

    [TestCase(false, "same", When.Always)]
    [TestCase(true, "other", When.Always)]
    [TestCase(true, "same", When.Exists)]
    public void MixedOrConditionalCommands_KeepTheIndividualOperations(bool combine, string second, When when)
    {
        var settings = new RedisSenderConfig { RedisDataType = RedisDataType.ListRightPush, When = when };
        Assert.That(settings.CombineSameKeyWrites, Is.False);
        settings.CombineSameKeyWrites = combine;
        var transaction = new Mock<ITransaction>();
        transaction.Setup(t => t.ExecuteAsync(CommandFlags.None)).ReturnsAsync(true);
        var sender = Sender(settings, transaction);
        var output = sender.SendChunk([Row("same", 1), Row(second, 2)]).ToArray();
        Assert.That(output, Has.Length.EqualTo(2));
        transaction.Verify(t => t.ListRightPushAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), when, CommandFlags.None),
            Times.Exactly(2));
    }

    [Test]
    public void BadPayload_FailsWithTheOriginalSdkCastAndDoesNotExecute()
    {
        var settings = new RedisSenderConfig { RedisDataType = RedisDataType.ListLeftPush, CombineSameKeyWrites = true };
        var transaction = new Mock<ITransaction>();
        var sender = Sender(settings, transaction);
        var bad = Row("same", 2) with { Body = "wrong" };
        var ex = Assert.Throws<InvalidCastException>(() => sender.SendChunk([Row("same", 1), bad]).ToArray());
        Assert.That(ex!.InnerException, Is.TypeOf<InvalidCastException>());
        transaction.Verify(t => t.ExecuteAsync(It.IsAny<CommandFlags>()), Times.Never);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CombinedWriteError_IsObservedOnceEvenIfTheEnvelopeSucceeded(bool transactional)
    {
        var settings = new RedisSenderConfig
        {
            RedisDataType = RedisDataType.ListLeftPush,
            CombineSameKeyWrites = true,
            UseTransactions = transactional,
            Retries = 3,
            RetryIntervalMs = 0
        };
        var db = new Mock<IDatabase>();
        var batch = new Mock<IBatch>();
        var transaction = new Mock<ITransaction>();
        db.Setup(x => x.CreateBatch(It.IsAny<object?>())).Returns(batch.Object);
        db.Setup(x => x.CreateTransaction(It.IsAny<object?>())).Returns(transaction.Object);
        transaction.Setup(t => t.ExecuteAsync(CommandFlags.None)).ReturnsAsync(true);
        var failure = new InvalidOperationException("command failed");
        static void Reject<T>(Mock<T> mock, Exception failure) where T : class, IDatabaseAsync
        {
            mock.Setup(t => t.ListLeftPushAsync("q", It.IsAny<RedisValue[]>(), When.Always, CommandFlags.None))
                .ThrowsAsync(failure);
        }
        Reject(transaction, failure);
        Reject(batch, failure);
        var sender = new RedisSender(settings, NullLogger.Instance, db.Object);
        var error = Assert.Throws<InvalidOperationException>(() => sender.SendChunk([Row("q", 1), Row("q", 2)]));
        Assert.That(error, Is.SameAs(failure));
        transaction.Verify(t => t.ExecuteAsync(CommandFlags.None), transactional ? Times.Once() : Times.Never());
        batch.Verify(t => t.Execute(), transactional ? Times.Never() : Times.Once());
    }
}
