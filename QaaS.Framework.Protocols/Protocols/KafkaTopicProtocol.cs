using System.Buffers;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Kafka;
using QaaS.Framework.SDK.Extensions;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using QaaS.Framework.Serialization;
using KafkaConsumerConfig = Confluent.Kafka.ConsumerConfig;
using KafkaProducerConfig = Confluent.Kafka.ProducerConfig;

namespace QaaS.Framework.Protocols.Protocols;

public class KafkaTopicProtocol : IReader, ISender, IDisposable
{
    private readonly ILogger _logger;
    private readonly IProducer<byte[]?, byte[]?>? _producer;

    private readonly IConsumer<byte[]?, byte[]?>? _consumer;

    private readonly int? _messageSendMaxRetries;
    private readonly double? _messageSendRetriesIntervalMs;
    private readonly Dictionary<string, object?>? _headers;
    private readonly KafkaHeaderCache? _defaultHeaders;
    private readonly string _topicName;
    private readonly byte[]? _defaultKafkaKey;
    private readonly int? _partition;
    private readonly TopicPartition? _assignedPartition;
    private readonly TopicPartition? _defaultDestination;
    private readonly int _manualPollIntervalMessages;
    private long _acceptedMessages;

    private readonly KafkaCommitMode _commitMode;
    private readonly int _commitBatchSize;
    // ConsumeResult.TopicPartition constructs a new object on every access.
    // Track the value pair until the offsets are handed to the client.
    private readonly Dictionary<(string Topic, Partition Partition), Offset> _pendingOffsets = new();
    private int _pendingReceipts;
    private (string Topic, Partition Partition)? _pendingPartition;
    private Offset _nextOffset;
    private readonly int? _flushTimeoutMs;
    private readonly Action<DeliveryReport<byte[]?, byte[]?>>? _deliveryHandler;
    private KafkaException? _deliveryError;

    public KafkaTopicProtocol(KafkaTopicReaderConfig configuration, ILogger logger)
        : this(configuration, logger, null) { }

    internal KafkaTopicProtocol(
        KafkaTopicReaderConfig configuration,
        ILogger logger,
        IConsumer<byte[]?, byte[]?>? consumer
    )
    {
        if (configuration.AssignedPartition is { } partition)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(partition, nameof(configuration.AssignedPartition));
            _assignedPartition = new TopicPartition(configuration.TopicName, new Partition(partition));
        }
        if (!Enum.IsDefined(configuration.CommitMode))
            throw new ArgumentOutOfRangeException(nameof(configuration.CommitMode));
        if (configuration.CommitMode == KafkaCommitMode.Batched)
            ArgumentOutOfRangeException.ThrowIfLessThan(configuration.CommitBatchSize, 1);
        _commitMode = configuration.CommitMode;
        _commitBatchSize = configuration.CommitBatchSize;
        _logger = logger;
        _topicName = configuration.TopicName!;
        if (consumer != null)
        {
            _consumer = consumer;
            return;
        }
        var builder = new ConsumerBuilder<byte[]?, byte[]?>(CreateConsumerConfig(configuration));
        if (_commitMode == KafkaCommitMode.Batched && _assignedPartition == null)
        {
            builder.SetPartitionsRevokedHandler((client, partitions) =>
                ReleasePartitions(client, partitions.Select(item => item.TopicPartition).ToArray(), lost: false));
            builder.SetPartitionsLostHandler((client, partitions) =>
                ReleasePartitions(client, partitions.Select(item => item.TopicPartition).ToArray(), lost: true));
        }
        _consumer = builder.Build();
    }

    internal static KafkaConsumerConfig CreateConsumerConfig(
        KafkaTopicReaderConfig configuration
    ) =>
        new()
        {
            SaslMechanism = configuration.SaslMechanism,
            SecurityProtocol = configuration.SecurityProtocol,
            SaslUsername = configuration.Username,
            SaslPassword = configuration.Password,
            BootstrapServers = string.Join(", ", configuration.HostNames!),
            GroupId = configuration.GroupId,
            RetryBackoffMs = configuration.RetryBackoffMs,
            RetryBackoffMaxMs = configuration.RetryBackoffMaxMs,
            SessionTimeoutMs = configuration.SessionTimeOutMs,
            AutoOffsetReset = configuration.AutoOffsetReset,
            EnableAutoCommit =
                configuration.CommitMode == KafkaCommitMode.PerMessage
                && configuration.EnableAutoCommit,
            EnableAutoOffsetStore =
                configuration.CommitMode == KafkaCommitMode.Batched ? false : null,
            HeartbeatIntervalMs = configuration.HeartbeatIntervalMs,
            PartitionAssignmentStrategy = configuration.PartitionAssignmentStrategy,
            MaxPollIntervalMs = configuration.MaxPollIntervalMs,
            FetchMinBytes = configuration.FetchMinBytes,
            FetchWaitMaxMs = configuration.FetchWaitMaxMs,
            MessageMaxBytes = configuration.MessageMaxBytes,
        };

    internal static KafkaProducerConfig CreateProducerConfig(
        KafkaTopicSenderConfig configuration
    ) =>
        new()
        {
            // OnDelivery reads only Error. Avoid retaining message bodies and rebuilding
            // headers for that callback. Broker acknowledgements and flush are unchanged.
            EnableDeliveryReports = configuration.ReportDeliveryErrors,
            DeliveryReportFields = "none",
            EnableBackgroundPoll = configuration.ManualPollIntervalMessages > 0 ? false : null,
            LingerMs = configuration.LingerMs,
            BatchSize = configuration.BatchSize,
            Acks = configuration.Acks,
            EnableIdempotence = configuration.EnableIdempotence,
            MessageTimeoutMs = configuration.MessageTimeoutMs,
            MaxInFlight = configuration.MaxInFlight,
            SaslMechanism = configuration.SaslMechanism,
            SecurityProtocol = configuration.SecurityProtocol,
            SaslUsername = configuration.Username,
            SaslPassword = configuration.Password,
            BootstrapServers = string.Join(", ", configuration.HostNames!),
            QueueBufferingMaxKbytes = configuration.QueueBufferingMaxKbytes,
            QueueBufferingMaxMessages = configuration.QueueBufferingMaxMessages,
            QueueBufferingBackpressureThreshold = configuration.QueueBufferingBackpressureThreshold,
            CompressionType = configuration.CompressionType,
            CompressionLevel = configuration.CompressionLevel,
            MessageMaxBytes = configuration.MessageMaxBytes,
        };

    public KafkaTopicProtocol(KafkaTopicSenderConfig configuration, ILogger logger)
        : this(configuration, logger, null) { }

    internal KafkaTopicProtocol(
        KafkaTopicSenderConfig configuration,
        ILogger logger,
        IProducer<byte[]?, byte[]?>? producer
    )
    {
        _logger = logger;
        ArgumentOutOfRangeException.ThrowIfNegative(configuration.ManualPollIntervalMessages);
        _manualPollIntervalMessages = configuration.ManualPollIntervalMessages;
        _producer =
            producer
            ?? new ProducerBuilder<byte[]?, byte[]?>(CreateProducerConfig(configuration)).Build();
        _flushTimeoutMs = configuration.FlushTimeoutMs;
        _deliveryHandler = configuration.ReportDeliveryErrors ? OnDelivery : null;
        if (configuration.TopicName != null)
            _defaultDestination = new TopicPartition(configuration.TopicName, new Partition(configuration.Partition));
        _headers = configuration.Headers;
        // A custom producer can retain and mutate the message after Produce returns.
        if (producer == null && _headers?.GetType() == typeof(Dictionary<string, object?>))
            _defaultHeaders = new KafkaHeaderCache();
        _topicName = configuration.TopicName!;
        _messageSendMaxRetries = configuration.MessageSendMaxRetries;
        _messageSendRetriesIntervalMs = configuration.MessageSendRetriesIntervalMs;
        _partition = configuration.Partition;
        _defaultKafkaKey =
            configuration.DefaultKafkaKey == null
                ? null
                : Encoding.UTF8.GetBytes(configuration.DefaultKafkaKey);
    }

    public SerializationType? GetSerializationType() => null;

    private string GetTopicName(Data<object> data) => data.MetaData?.Kafka?.TopicName ?? _topicName;

    private TopicPartition GetDestination(Data<object> data)
    {
        if (data.MetaData?.Kafka?.TopicName == null && _defaultDestination != null)
            return _defaultDestination;

        return new TopicPartition(GetTopicName(data), new Partition(_partition!.Value));
    }

    private static Dictionary<string, object?>? DecodeHeaders(Headers? headers)
    {
        if (headers == null)
            return null;

        var decoded = new Dictionary<string, object?>(headers.Count, StringComparer.Ordinal);
        if (headers.Count == 0)
            return decoded;

        // Preserve the first occurrence order and decode only the last value for a
        // repeated key. An earlier value can be null even when the last value is valid.
        foreach (var header in headers)
            decoded[header.Key] = header;

        foreach (var (key, value) in decoded)
            decoded[key] = DecodeHeader(((IHeader)value!).GetValueBytes());

        return decoded;
    }

    private static string DecodeHeader(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (Ascii.IsValid(bytes))
            return Encoding.ASCII.GetString(bytes);
        if (bytes.Length > 64 * 1024)
            return Encoding.UTF8.GetString(bytes);

        // Kafka header values can contain arbitrary bytes. Decode once with the same
        // UTF-8 replacement fallback. One char per byte covers the worst case.
        char[]? rented = null;
        Span<char> buffer = bytes.Length <= 256
            ? stackalloc char[bytes.Length]
            : (rented = ArrayPool<char>.Shared.Rent(bytes.Length));
        try
        {
            var written = Encoding.UTF8.GetChars(bytes, buffer);
            return new string(buffer[..written]);
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented, clearArray: true);
        }
    }

    private Headers? GetHeaders(Data<object> data, out KafkaHeaderCache.Snapshot? snapshot)
    {
        snapshot = null;
        var overrides = data.MetaData?.Kafka?.Headers;
        if (overrides != null)
            return KafkaHeaderCache.Encode(overrides);
        if (_headers == null)
            return null;
        snapshot = _defaultHeaders?.Take(_headers);
        return snapshot?.Encoded ?? KafkaHeaderCache.Encode(_headers);
    }

    public DetailedData<object>? Read(TimeSpan timeoutMs)
    {
        var consumedResult = _consumer!.Consume(timeoutMs);
        if (consumedResult == null)
        {
            if (_commitMode == KafkaCommitMode.Batched)
                CommitPending(_consumer);
            return null;
        }
        var data = new DetailedData<object>
        {
            Body = consumedResult.Message.Value,
            MetaData = new MetaData
            {
                Kafka = new Kafka
                {
                    MessageKey = consumedResult.Message.Key,
                    Headers = DecodeHeaders(consumedResult.Message.Headers),
                },
            },
            Timestamp = consumedResult.Message.Timestamp.UtcDateTime,
        };
        if (_commitMode == KafkaCommitMode.PerMessage)
            _consumer.Commit(consumedResult);
        else
        {
            var partition = (consumedResult.Topic, consumedResult.Partition);
            if (_pendingPartition != partition)
            {
                StoreOffset();
                _pendingPartition = partition;
            }
            _nextOffset = consumedResult.Offset + 1;
            if (++_pendingReceipts >= _commitBatchSize)
                CommitPending(_consumer);
        }
        return data;
    }

    private void StoreOffset()
    {
        if (_pendingPartition is { } partition)
        {
            _pendingOffsets[partition] = _nextOffset;
            _pendingPartition = null;
        }
    }

    internal void CommitPending(
        IConsumer<byte[]?, byte[]?> client,
        IEnumerable<TopicPartition>? partitions = null
    )
    {
        // A single partition needs no hash table or per-record TopicPartition.
        if (partitions == null && _pendingOffsets.Count == 0 && _pendingPartition is { } current)
        {
            CommitSinglePartition(client, new TopicPartitionOffset(current.Topic, current.Partition, _nextOffset));
            _pendingPartition = null;
            _pendingReceipts = 0;
            return;
        }

        StoreOffset();
        if (_pendingOffsets.Count == 0)
            return;

        if (partitions == null)
        {
            var batch = new TopicPartitionOffset[_pendingOffsets.Count];
            var index = 0;
            foreach (var (partition, next) in _pendingOffsets)
                batch[index++] = new TopicPartitionOffset(partition.Topic, partition.Partition, next);
            client.Commit(batch);
            _pendingOffsets.Clear();
            _pendingReceipts = 0;
            return;
        }

        var selected = partitions.Select(partition => (partition.Topic, partition.Partition)).ToHashSet();
        var offsets = _pendingOffsets
            .Where(item => selected.Contains(item.Key))
            .Select(item => new TopicPartitionOffset(item.Key.Topic, item.Key.Partition, item.Value))
            .ToArray();
        if (offsets.Length == 0)
            return;
        client.Commit(offsets); // Keep pending offsets if the commit fails.
        foreach (var offset in offsets)
            _pendingOffsets.Remove((offset.Topic, offset.Partition));
        if (_pendingOffsets.Count == 0)
            _pendingReceipts = 0;
    }

    // Confluent may put the actual failure on a partition and report only Local_Partial outside.
    private static Error CommitError(KafkaException failure, TopicPartitionOffset offset) =>
        failure is TopicPartitionOffsetException { Results: [var result] }
        && result.TopicPartitionOffset.Equals(offset)
            ? result.Error
            : failure.Error;

    private void CommitSinglePartition(IConsumer<byte[]?, byte[]?> client, TopicPartitionOffset offset)
    {
        // A coordinator change can outlast the client's built-in retries. Only a fixed
        // assignment keeps ownership across calls. A local queue timeout means the
        // request was not sent. Do not treat an in-flight timeout the same way.
        var batch = new[] { offset };
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                client.Commit(batch);
                return;
            }
            catch (KafkaException error) when (
                _assignedPartition != null
                && attempt < 2
                && !error.Error.IsFatal
                && CommitError(error, offset) is { IsFatal: false } cause
                && cause.Code is ErrorCode.GroupLoadInProgress
                    or ErrorCode.GroupCoordinatorNotAvailable
                    or ErrorCode.NotCoordinatorForGroup
                    or ErrorCode.Local_TimedOutQueue
            )
            {
                var delayMs = (attempt + 1) * 100;
                _logger.LogWarning(
                    "Kafka commit returned {ErrorCode}. Retrying commit for {TopicPartitionOffset} in {DelayMs} ms",
                    cause.Code,
                    offset,
                    delayMs
                );
                // Keep the synchronous reader on its current receipt until the commit finishes.
                Thread.Sleep(delayMs);
            }
        }
    }

    internal void ReleasePartitions(IConsumer<byte[]?, byte[]?> client, TopicPartition[] partitions, bool lost)
    {
        // Never acknowledge records after ownership has changed, including after a failed revoke commit.
        try
        {
            if (!lost)
                CommitPending(client, partitions);
        }
        finally
        {
            ForgetPartitions(partitions);
        }
    }

    internal void ForgetPartitions(IEnumerable<TopicPartition> partitions)
    {
        StoreOffset();
        foreach (var partition in partitions)
            _pendingOffsets.Remove((partition.Topic, partition.Partition));
        if (_pendingOffsets.Count == 0)
            _pendingReceipts = 0;
    }

    private void ThrowDeliveryError()
    {
        var error = Volatile.Read(ref _deliveryError);
        if (error != null)
            throw error;
    }

    private void OnDelivery(DeliveryReport<byte[]?, byte[]?> report)
    {
        if (report.Error.IsError)
            Interlocked.CompareExchange(ref _deliveryError, new KafkaException(report.Error), null);
    }

    public DetailedData<object> Send(Data<object> dataToSend)
    {
        ThrowDeliveryError();
        for (
            var retry = 1;
            retry <= _messageSendMaxRetries;
            retry++, Thread.Sleep(TimeSpan.FromMilliseconds(_messageSendRetriesIntervalMs!.Value))
        )
        {
            // A full local queue may need a poll before another Produce will fit.
            if (_manualPollIntervalMessages > 0 && retry > 1)
                _producer!.Poll(TimeSpan.Zero);

            try
            {
                _producer!.Produce(
                    GetDestination(dataToSend),
                    new Message<byte[]?, byte[]?>
                    {
                        Key = dataToSend.MetaData?.Kafka?.MessageKey ?? _defaultKafkaKey,
                        Value = dataToSend.GetByteBody(),
                        Headers = GetHeaders(dataToSend, out var snapshot),
                    },
                    _deliveryHandler
                );
                // The built-in producer has copied the header bytes by this point.
                if (snapshot != null)
                    _defaultHeaders!.Return(snapshot);
                // Poll outside the retry handler. A poll failure must never repeat an accepted send.
                break;
            }
            catch (KafkaException produceException) when (retry <= _messageSendMaxRetries - 1)
            {
                _logger.LogWarning(
                    "Exception occurred while sending message to KafkaTopic {DestinationName}"
                        + " - {ProduceException}. Retry {Retry}/{ConfiguredMaxRetries} failed",
                    GetTopicName(dataToSend),
                    produceException,
                    retry,
                    _messageSendMaxRetries
                );
            }
        }

        if (_manualPollIntervalMessages > 0 && _messageSendMaxRetries > 0 &&
            Interlocked.Increment(ref _acceptedMessages) % _manualPollIntervalMessages == 0)
            _producer!.Poll(TimeSpan.Zero);
        return dataToSend.CloneDetailed();
    }

    public void Connect()
    {
        if (_assignedPartition == null)
            _consumer?.Subscribe(_topicName);
        else
            _consumer!.Assign(_assignedPartition);
    }

    public void Disconnect()
    {
        if (_producer != null)
        {
            if (_flushTimeoutMs.HasValue)
            {
                var remaining = _producer.Flush(TimeSpan.FromMilliseconds(_flushTimeoutMs.Value));
                if (remaining != 0)
                    throw new TimeoutException(
                        $"Kafka flush deadline expired with {remaining} outstanding records."
                    );
            }
            else
                _producer.Flush();
            ThrowDeliveryError();
        }
        if (_assignedPartition != null)
        {
            var committed = false;
            try
            {
                if (_commitMode == KafkaCommitMode.Batched)
                    CommitPending(_consumer!);
                committed = true;
            }
            finally
            {
                // The next assignment must never retry a failed final commit from this one.
                _pendingPartition = null;
                _pendingOffsets.Clear();
                _pendingReceipts = 0;
                try
                {
                    _consumer!.Unassign();
                }
                catch (KafkaException cleanup) when (!committed)
                {
                    _logger.LogWarning(cleanup, "Failed to unassign Kafka partition after the final commit failed");
                }
            }
        }
        else if (_consumer != null && _commitMode == KafkaCommitMode.Batched)
        {
            try
            {
                CommitPending(_consumer);
            }
            finally
            {
                _consumer.Close();
            }
        }
        else
            _consumer?.Unsubscribe();
    }

    public void Dispose()
    {
        _producer?.Dispose();
        _consumer?.Dispose();
    }
}
