using System.ComponentModel.DataAnnotations;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Kafka;
using QaaS.Framework.Protocols.Protocols;
using Record = Confluent.Kafka.ConsumeResult<byte[]?, byte[]?>;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class KafkaPartitionReaderTests
{
    private static KafkaTopicReaderConfig Config() =>
        new()
        {
            TopicName = "events",
            GroupId = "worker",
            HostNames = ["127.0.0.1:1"],
            SecurityProtocol = SecurityProtocol.Plaintext,
        };

    private static KafkaTopicProtocol Create(
        KafkaTopicReaderConfig config,
        out Mock<IConsumer<byte[]?, byte[]?>> client
    )
    {
        client = new Mock<IConsumer<byte[]?, byte[]?>>();
        return new KafkaTopicProtocol(config, NullLogger.Instance, client.Object);
    }

    private static Record Item(int offset) => new()
    {
        TopicPartitionOffset = new TopicPartitionOffset("events", 3, offset),
        Message = new Message<byte[]?, byte[]?> { Value = [(byte)offset], Timestamp = new Timestamp(DateTime.UtcNow) },
    };

    [TestCase(null, null)]
    [TestCase(450, null)]
    [TestCase(null, 2500)]
    [TestCase(900, 2500)]
    [TestCase(1, 1)]
    [TestCase(300000, 300000)]
    public void Consumer_BackoffOnlyOverridesExplicitValues(int? initial, int? maximum)
    {
        var config = Config() with
        {
            Username = "local",
            Password = "local",
            RetryBackoffMs = initial,
            RetryBackoffMaxMs = maximum,
        };
        Validator.ValidateObject(config, new ValidationContext(config), validateAllProperties: true);

        var options = KafkaTopicProtocol.CreateConsumerConfig(config);

        Assert.That(options.RetryBackoffMs, Is.EqualTo(initial));
        Assert.That(options.RetryBackoffMaxMs, Is.EqualTo(maximum));
    }

    [Test]
    public void Consumer_WithValidBackoff_StillChecksTheHeartbeatInterval()
    {
        var config = Config() with
        {
            Username = "local",
            Password = "local",
            RetryBackoffMs = 450,
            RetryBackoffMaxMs = 2000,
            HeartbeatIntervalMs = 10000,
            SessionTimeOutMs = 9000,
        };

        var error = Assert.Throws<ValidationException>(() =>
            Validator.ValidateObject(config, new ValidationContext(config), validateAllProperties: true));
        Assert.That(error!.Message, Does.Contain(nameof(KafkaTopicReaderConfig.HeartbeatIntervalMs)));
    }

    [TestCase(0, 500)]
    [TestCase(100, 300001)]
    [TestCase(900, 800)]
    public void InvalidBackoff_IsRejected(int initial, int maximum)
    {
        var config = Config() with
        {
            Username = "local",
            Password = "local",
            RetryBackoffMs = initial,
            RetryBackoffMaxMs = maximum,
        };

        var error = Assert.Throws<ValidationException>(() =>
            Validator.ValidateObject(config, new ValidationContext(config), validateAllProperties: true));
        Assert.That(error!.Message, Does.Contain("RetryBackoff"));
    }

    [Test]
    public void AssignedPartition_UsesTheRequestedPartitionAndCommitsEveryRecordByDefault()
    {
        using var reader = Create(Config() with { AssignedPartition = 3 }, out var client);
        var item = Item(7);
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(item);
        reader.Connect();
        Assert.That(reader.Read(TimeSpan.Zero)!.Body, Is.SameAs(item.Message.Value));
        client.Verify(c => c.Commit(item), Times.Once);
        reader.Disconnect();
        client.Verify(c => c.Assign(It.Is<TopicPartition>(p => p.Topic == "events" && p.Partition.Value == 3)), Times.Once);
        client.Verify(c => c.Subscribe(It.IsAny<string>()), Times.Never);
        client.Verify(c => c.Unassign(), Times.Once);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void CommitBatch_CommitsBoundariesAndFinalPartialBatchOnce(bool emptyRead)
    {
        using var reader = Create(Config() with { AssignedPartition = 3, CommitMode = KafkaCommitMode.Batched, CommitBatchSize = 2, EnableAutoCommit = false }, out var client);
        var first = Item(51);
        var second = Item(63);
        var last = Item(64);
        client.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>()))
            .Returns(first).Returns(second).Returns(last);
        reader.Connect();
        reader.Read(TimeSpan.Zero);
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Never);
        reader.Read(TimeSpan.Zero);
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v=> v.Single().Partition.Value==3 && v.Single().Offset.Value==second.Offset.Value+1)), Times.Once);
        reader.Read(TimeSpan.Zero);
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v=> v.Single().Partition.Value==3 && v.Single().Offset.Value==last.Offset.Value+1)), Times.Never);
        if (emptyRead)
        {
            Assert.That(reader.Read(TimeSpan.Zero), Is.Null);
            client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v=> v.Single().Partition.Value==3 && v.Single().Offset.Value==last.Offset.Value+1)), Times.Once);
        }
        reader.Disconnect();
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v=> v.Single().Partition.Value==3 && v.Single().Offset.Value==last.Offset.Value+1)), Times.Once);
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Exactly(2));
        Assert.That(client.Invocations.Last().Method.Name, Is.EqualTo(nameof(IConsumer<byte[],byte[]>.Unassign)));
    }

    [TestCase(-1, 1, false)]
    [TestCase(1, 0, false)]
    [TestCase(1, -1, false)]
    public void InvalidReaderSettings_FailBeforeCreatingConsumer(int? partition, int batch, bool auto)
    {
        var config = Config() with { AssignedPartition = partition, CommitMode = KafkaCommitMode.Batched, CommitBatchSize = batch, EnableAutoCommit = auto };
        Assert.Catch<ArgumentException>(() =>
        {
            using var protocol = new KafkaTopicProtocol(config, NullLogger.Instance);
        });
    }

    [Test]
    public void CommitFailure_IsVisibleAndDoesNotClearThePendingRecord()
    {
        using var reader = Create(Config() with { AssignedPartition = 3, CommitMode = KafkaCommitMode.Batched, CommitBatchSize = 2, EnableAutoCommit = false }, out var client);
        var first = Item(10);
        var second = Item(11);
        client.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>())).Returns(first).Returns(second);
        client.SetupSequence(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v=> v.Single().Partition.Value==3 && v.Single().Offset.Value==second.Offset.Value+1))).Throws(new InvalidOperationException("commit failed")).Pass();
        reader.Connect();
        reader.Read(TimeSpan.Zero);
        Assert.Throws<InvalidOperationException>(() => reader.Read(TimeSpan.Zero));
        reader.Disconnect();
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v=> v.Single().Partition.Value==3 && v.Single().Offset.Value==second.Offset.Value+1)), Times.Exactly(2));
    }

    [Test]
    public void DisposingAnInterruptedReader_DoesNotAcknowledgeRemainingRecords()
    {
        var reader = Create(Config() with { AssignedPartition = 3, CommitMode = KafkaCommitMode.Batched, CommitBatchSize = 8, EnableAutoCommit = false }, out var client);
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(77));
        reader.Connect();
        reader.Read(TimeSpan.Zero);
        reader.Dispose();
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Never);
        client.Verify(c => c.Dispose(), Times.Once);
    }

    [Test]
    public void BatchedGroup_WhenCommitFailsOnIdle_RetriesOnCleanDisconnect()
    {
        var config = Config() with { CommitMode = KafkaCommitMode.Batched };
        using var reader = Create(config, out var client);
        client.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(23));
        client.SetupSequence(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Throws(new InvalidOperationException("commit failed")).Pass();
        reader.Connect();
        reader.Read(TimeSpan.Zero);
        Assert.Throws<InvalidOperationException>(() => reader.Read(TimeSpan.Zero));
        reader.Disconnect();
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(os => os.Single().Offset.Value == 24)), Times.Exactly(2));
    }

    [Test]
    public void BatchedGroup_CoordinatorLoadingAtBatchBoundary_FailsReadBeforeFinalCommit()
    {
        var config = Config() with { CommitMode = KafkaCommitMode.Batched, CommitBatchSize = 2 };
        using var reader = Create(config, out var client);
        var failure = new KafkaException(new Error(ErrorCode.GroupLoadInProgress));
        client.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(10)).Returns(Item(11));
        var next = new TopicPartitionOffset("events", 3, 12);
        client.SetupSequence(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v => v.Single().Equals(next))))
            .Throws(failure).Pass();

        reader.Connect();
        Assert.That(reader.Read(TimeSpan.Zero), Is.Not.Null);
        Assert.That(Assert.Throws<KafkaException>(() => reader.Read(TimeSpan.Zero)), Is.SameAs(failure));
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Once);

        reader.Disconnect();
        client.Verify(c => c.Consume(It.IsAny<TimeSpan>()), Times.Exactly(2));
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v => v.Single().Equals(next))), Times.Exactly(2));
        client.Verify(c => c.Close(), Times.Once);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BatchedGroup_CoordinatorUnavailableOnReadAndDisconnect_CommitsOnRevokeOnlyIfOwned(
        bool lost
    )
    {
        var config = Config() with { CommitMode = KafkaCommitMode.Batched, CommitBatchSize = 1 };
        using var reader = Create(config, out var client);
        var readFailure = new KafkaException(new Error(ErrorCode.GroupLoadInProgress));
        var disconnectFailure = new KafkaException(new Error(ErrorCode.GroupLoadInProgress));
        var next = new TopicPartitionOffset("events", 3, 12);
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(11));
        client
            .SetupSequence(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Throws(readFailure)
            .Throws(disconnectFailure)
            .Pass();
        client
            .Setup(c => c.Close())
            .Callback(() => reader.ReleasePartitions(client.Object, [next.TopicPartition], lost));

        reader.Connect();
        Assert.That(
            Assert.Throws<KafkaException>(() => reader.Read(TimeSpan.Zero)),
            Is.SameAs(readFailure)
        );
        Assert.That(Assert.Throws<KafkaException>(reader.Disconnect), Is.SameAs(disconnectFailure));

        var attempts = Times.Exactly(lost ? 2 : 3);
        client.Verify(
            c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(v => v.Single().Equals(next))),
            attempts
        );

        reader.CommitPending(client.Object); // Neither callback leaves an offset for a future owner.
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), attempts);
        client.Verify(c => c.Consume(It.IsAny<TimeSpan>()), Times.Once);
        client.Verify(c => c.Close(), Times.Once);
    }

    [Test]
    public void BatchedGroup_CommitFailsDuringRevoke_NeverRetriesRevokedOffset()
    {
        using var reader = Create(Config() with { CommitMode = KafkaCommitMode.Batched }, out var client);
        var kept = Item(12);
        kept.Partition = 1;
        client.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(42)).Returns(kept);
        client.Setup(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(offsets =>
                offsets.Any(o => o.Partition.Value == 3))))
            .Throws(new KafkaException(new Error(ErrorCode.RebalanceInProgress)));
        reader.Connect();
        reader.Read(TimeSpan.Zero);
        reader.Read(TimeSpan.Zero);

        var error = Assert.Throws<KafkaException>(() =>
            reader.ReleasePartitions(client.Object, [new TopicPartition("events", 3)], lost: false));
        Assert.That(error!.Error.Code, Is.EqualTo(ErrorCode.RebalanceInProgress));

        reader.Disconnect();
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(offsets =>
            offsets.Single().Partition.Value == 3 && offsets.Single().Offset.Value == 43)), Times.Once);
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(offsets =>
            offsets.Single().Partition.Value == 1 && offsets.Single().Offset.Value == 13)), Times.Once);
        client.Verify(c => c.Close(), Times.Once);
    }

    [Test]
    public void BatchedGroup_FinalCommitFails_ClosesAndPropagatesTheError()
    {
        using var reader = Create(Config() with { CommitMode = KafkaCommitMode.Batched }, out var client);
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(12));
        client.Setup(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Throws(new KafkaException(new Error(ErrorCode.IllegalGeneration)));
        reader.Connect();
        reader.Read(TimeSpan.Zero);

        var error = Assert.Throws<KafkaException>(reader.Disconnect);
        Assert.That(error!.Error.Code, Is.EqualTo(ErrorCode.IllegalGeneration));
        client.Verify(c => c.Close(), Times.Once);
    }

    [Test]
    public void CommitBatch_KeepsEqualPartitionNumbersOnDifferentTopicsSeparate()
    {
        var config = Config() with { CommitMode = KafkaCommitMode.Batched, CommitBatchSize = 4 };
        using var reader = Create(config, out var client);
        var other = Item(8);
        other.Topic = "other";
        var differentPartition = Item(12);
        differentPartition.Partition = 1;
        var commits = new List<TopicPartitionOffset[]>();
        client.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>()))
            .Returns(Item(5)).Returns(other).Returns(differentPartition).Returns(Item(6));
        client.Setup(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Callback<IEnumerable<TopicPartitionOffset>>(values => commits.Add(values.ToArray()));

        reader.Connect();
        for (var index = 0; index < 4; index++)
            reader.Read(TimeSpan.Zero);
        reader.Disconnect();

        Assert.That(commits.Single(), Is.EquivalentTo(new[]
        {
            new TopicPartitionOffset("events", 3, 7),
            new TopicPartitionOffset("events", 1, 13),
            new TopicPartitionOffset("other", 3, 9),
        }));
    }

    [Test]
    public void BatchedGroup_RevokeLoseAndReacquire_CommitOnlyTheLatestOwnedOffsets()
    {
        var config = Config() with { CommitMode = KafkaCommitMode.Batched, CommitBatchSize = 50 };
        using var reader = Create(config, out var client);
        var commits = new List<TopicPartitionOffset[]>();
        client.Setup(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Callback<IEnumerable<TopicPartitionOffset>>(values => commits.Add(values.ToArray()));
        var alternate = Item(10);
        alternate.Topic = "Events";
        var sibling = Item(100);
        sibling.Partition = 4;
        client.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>()))
            .Returns(Item(5)).Returns(alternate).Returns(sibling).Returns(Item(13))
            .Returns(Item(2)).Returns(Item(3));

        reader.Connect();
        for (var i = 0; i < 4; i++)
            reader.Read(TimeSpan.Zero);
        reader.ReleasePartitions(client.Object, [alternate.TopicPartition], lost: true);
        reader.ReleasePartitions(client.Object, [new TopicPartition("events", 3)], lost: false);
        reader.Read(TimeSpan.Zero);
        reader.Read(TimeSpan.Zero);
        reader.Disconnect();

        Assert.That(commits, Has.Count.EqualTo(2));
        Assert.That(commits[0].Single(), Is.EqualTo(new TopicPartitionOffset("events", 3, 14)));
        Assert.That(commits[1], Is.EquivalentTo(new[]
        {
            new TopicPartitionOffset("events", 4, 101),
            new TopicPartitionOffset("events", 3, 4),
        }));
    }

    [TestCase(false, ErrorCode.GroupLoadInProgress)]
    [TestCase(false, ErrorCode.NotCoordinatorForGroup)]
    [TestCase(true, ErrorCode.GroupCoordinatorNotAvailable)]
    [TestCase(false, ErrorCode.Local_TimedOutQueue)]
    public void AssignedBatch_WhenCommitCanBeRetried_RetriesOnlyTheSameOffset(bool disconnect, ErrorCode code)
    {
        var config = Config() with
        {
            AssignedPartition = 3,
            CommitMode = KafkaCommitMode.Batched,
            CommitBatchSize = disconnect ? 5 : 1,
        };
        using var reader = Create(config, out var client);
        var record = Item(63);
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(record);
        client.SetupSequence(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Throws(new KafkaException(new Error(code))).Pass();

        reader.Connect();
        Assert.That(reader.Read(TimeSpan.Zero)!.Body, Is.SameAs(record.Message.Value));
        reader.Disconnect();

        client.Verify(c => c.Consume(It.IsAny<TimeSpan>()), Times.Once);
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(batch =>
            batch.Single().Equals(new TopicPartitionOffset("events", 3, 64)))), Times.Exactly(2));
        client.Verify(c => c.Unassign(), Times.Once);
    }

    [TestCase(3, 3, ErrorCode.NotCoordinatorForGroup, false, true)]
    [TestCase(null, 3, ErrorCode.NotCoordinatorForGroup, false, false)]
    [TestCase(3, 2, ErrorCode.NotCoordinatorForGroup, false, false)]
    [TestCase(3, 3, ErrorCode.NotCoordinatorForGroup, true, false)]
    [TestCase(3, 3, ErrorCode.GroupAuthorizationFailed, false, false)]
    [TestCase(3, 3, ErrorCode.RequestTimedOut, false, false)]
    public void Batch_PartitionErrorsOnlyRetryTheSameOwnedOffset(
        int? assigned,
        int failedPartition,
        ErrorCode code,
        bool moreResults,
        bool retry
    )
    {
        var config = Config() with
        {
            AssignedPartition = assigned,
            CommitMode = KafkaCommitMode.Batched,
            CommitBatchSize = 1,
        };
        using var reader = Create(config, out var client);
        var offset = new TopicPartitionOffset("events", failedPartition, 8);
        var results = new List<TopicPartitionOffsetError> { new(offset, new Error(code)) };
        if (moreResults)
            results.Add(new(new TopicPartitionOffset("events", 4, 9), new Error(ErrorCode.NoError)));
        var failure = new TopicPartitionOffsetException(results);
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(7));
        client.SetupSequence(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Throws(failure).Pass();

        reader.Connect();
        if (retry)
            Assert.That(reader.Read(TimeSpan.Zero), Is.Not.Null);
        else
            Assert.That(Assert.Throws<TopicPartitionOffsetException>(() => reader.Read(TimeSpan.Zero)), Is.SameAs(failure));
        client.Verify(c => c.Consume(It.IsAny<TimeSpan>()), Times.Once);
        client.Verify(c => c.Commit(It.Is<IEnumerable<TopicPartitionOffset>>(batch =>
            batch.Single().Equals(new TopicPartitionOffset("events", 3, 8)))), Times.Exactly(retry ? 2 : 1));
    }

    [Test]
    public void AssignedBatch_WhenCoordinatorRemainsUnavailable_PropagatesFinalFailureAndUnassigns()
    {
        var config = Config() with { AssignedPartition = 3, CommitMode = KafkaCommitMode.Batched };
        using var reader = Create(config, out var client);
        var failure = new KafkaException(new Error(ErrorCode.GroupLoadInProgress));
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(7));
        client.Setup(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>())).Throws(failure);

        reader.Connect();
        reader.Read(TimeSpan.Zero);
        Assert.That(Assert.Throws<KafkaException>(() => reader.Disconnect()), Is.SameAs(failure));
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Exactly(3));
        client.Verify(c => c.Unassign(), Times.Once);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AssignedBatch_UnassignFailureDoesNotHideACommitFailure(bool commitFails)
    {
        var config = Config() with { AssignedPartition = 3, CommitMode = KafkaCommitMode.Batched };
        var client = new Mock<IConsumer<byte[]?, byte[]?>>();
        var logger = new Mock<ILogger>();
        using var reader = new KafkaTopicProtocol(config, logger.Object, client.Object);
        var commit = new KafkaException(new Error(ErrorCode.GroupAuthorizationFailed));
        var cleanup = new KafkaException(new Error(ErrorCode.Local_State));
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(7));
        if (commitFails)
            client.Setup(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>())).Throws(commit);
        client.Setup(c => c.Unassign()).Throws(cleanup);

        reader.Connect();
        reader.Read(TimeSpan.Zero);
        var error = Assert.Throws<KafkaException>(() => reader.Disconnect());
        Assert.That(error, Is.SameAs(commitFails ? commit : cleanup));
        client.Verify(c => c.Unassign(), Times.Once);
        var warnings = logger.Invocations.Where(i =>
            i.Method.Name == nameof(ILogger.Log) && Equals(i.Arguments[0], LogLevel.Warning));
        Assert.That(warnings.Select(i => i.Arguments[3]), Is.EqualTo(commitFails ? new[] { cleanup } : Array.Empty<KafkaException>()));
    }

    [Test]
    public void AssignedBatch_WhenACommitBecomesUnauthorized_StopsRetrying()
    {
        var config = Config() with
        {
            AssignedPartition = 3,
            CommitMode = KafkaCommitMode.Batched,
            CommitBatchSize = 1,
        };
        using var reader = Create(config, out var client);
        var failure = new KafkaException(new Error(ErrorCode.GroupAuthorizationFailed));
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(7));
        client.SetupSequence(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Throws(new KafkaException(new Error(ErrorCode.NotCoordinatorForGroup)))
            .Throws(failure);

        reader.Connect();
        Assert.That(Assert.Throws<KafkaException>(() => reader.Read(TimeSpan.Zero)), Is.SameAs(failure));
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Exactly(2));
    }

    [TestCase(null, ErrorCode.NotCoordinatorForGroup)]
    [TestCase(null, ErrorCode.GroupCoordinatorNotAvailable)]
    [TestCase(null, ErrorCode.GroupLoadInProgress)]
    [TestCase(null, ErrorCode.Local_TimedOutQueue)]
    [TestCase(3, ErrorCode.Local_TimedOut)]
    [TestCase(3, ErrorCode.RequestTimedOut)]
    [TestCase(3, ErrorCode.GroupAuthorizationFailed)]
    [TestCase(3, ErrorCode.RebalanceInProgress)]
    public void Batch_WhenGroupManagedOrAnotherErrorOccurs_DoesNotRetry(int? partition, ErrorCode code)
    {
        var config = Config() with
        {
            AssignedPartition = partition,
            CommitMode = KafkaCommitMode.Batched,
            CommitBatchSize = 1,
        };
        using var reader = Create(config, out var client);
        var failure = new KafkaException(new Error(code));
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(7));
        client.Setup(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>())).Throws(failure);

        reader.Connect();
        Assert.That(Assert.Throws<KafkaException>(() => reader.Read(TimeSpan.Zero)), Is.SameAs(failure));
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Once);
    }

    [Test]
    public void AssignedPartition_WhenFinalCommitFails_ReleasesOwnershipAndForgetsThatBatch()
    {
        var config = Config() with { AssignedPartition = 3, CommitMode = KafkaCommitMode.Batched };
        using var reader = Create(config, out var client);
        client.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(Item(18));
        client.Setup(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()))
            .Throws(new KafkaException(new Error(ErrorCode.Local_TimedOut)));

        reader.Connect();
        reader.Read(TimeSpan.Zero);
        var error = Assert.Throws<KafkaException>(() => reader.Disconnect());
        Assert.That(error?.Error.Code, Is.EqualTo(ErrorCode.Local_TimedOut));
        client.Verify(c => c.Unassign(), Times.Once);

        reader.Connect();
        reader.Disconnect();
        client.Verify(c => c.Commit(It.IsAny<IEnumerable<TopicPartitionOffset>>()), Times.Once);
        client.Verify(c => c.Unassign(), Times.Exactly(2));
    }
}
