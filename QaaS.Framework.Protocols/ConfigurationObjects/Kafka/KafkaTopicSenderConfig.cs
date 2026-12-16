using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Confluent.Kafka;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Kafka;

public record KafkaTopicSenderConfig : BaseKafkaTopicProtocolConfig, ISenderConfig
{
    /// <summary>
    /// Zero keeps the client's background event thread. A positive value services
    /// delivery reports on the publishing thread every N sends and when flushing.
    /// </summary>
    [
        Range(0, int.MaxValue),
        DefaultValue(0),
        Description(
            "Poll Kafka client events on the sending thread every N messages. Leave at 0 for background polling. "
                + "Positive values can reduce shutdown time for short runs but defer callbacks during idle periods. "
                + "Disconnect still flushes outstanding messages and delivery reports."
        )
    ]
    public int ManualPollIntervalMessages { get; set; }

    [
        Description(
            "Optional producer batching delay in milliseconds. Omitted uses the Kafka client default."
        ),
        Range(0d, 900000d)
    ]
    public double? LingerMs { get; set; }

    [
        Description(
            "Optional producer batch size in bytes, distinct from Runner ChunkSize. Omitted uses the Kafka client default."
        ),
        Range(1, int.MaxValue)
    ]
    public int? BatchSize { get; set; }

    [Description(
        "Optional broker acknowledgement policy. When omitted, the Kafka client default applies."
    )]
    public Acks? Acks { get; set; }

    [Description(
        "Optional idempotent producer. The Kafka client validates compatibility with acknowledgements and in-flight limits."
    )]
    public bool? EnableIdempotence { get; set; }

    [
        Description(
            "Optional delivery timeout in milliseconds. Omitted uses the Kafka client default."
        ),
        Range(0, int.MaxValue)
    ]
    public int? MessageTimeoutMs { get; set; }

    [
        Description(
            "Optional maximum in-flight requests per broker connection. Omitted uses the Kafka client default."
        ),
        Range(1, int.MaxValue)
    ]
    public int? MaxInFlight { get; set; }

    [
        Description(
            "Optional flush deadline in milliseconds. Disconnect fails if records remain undelivered. When omitted, Disconnect waits for the producer flush without a deadline."
        ),
        Range(1, int.MaxValue)
    ]
    public int? FlushTimeoutMs { get; set; }

    [
        Description(
            "Report asynchronous delivery failures on a subsequent Send or Disconnect. Send completes when the record is enqueued; broker delivery is asynchronous."
        ),
        DefaultValue(false)
    ]
    public bool ReportDeliveryErrors { get; set; }

    [Required, Description("Name of the topic to read messages from")]
    public string? TopicName { get; set; }

    [
        Description(
            "The default kafka message key given if no key is given in the generated data under `MetaData` in the kafka key field"
        ),
        DefaultValue(null)
    ]
    public string? DefaultKafkaKey { get; set; } = null;

    [
        Range(int.MinValue, int.MaxValue),
        Description(
            "The Kafka partition to produce to, by default -1 is treated as Partition.Any which will mean it uses an unspecified / unknown partition."
        ),
        DefaultValue(-1)
    ]
    public int Partition { get; set; } = -1; // -1 is like Partition.any

    [
        Description("Max amount of retries when message send to Kafka Topic failed."),
        Range(1, int.MaxValue),
        DefaultValue(10)
    ]
    public int MessageSendMaxRetries { get; set; } = 10;

    [
        Description(
            "Time interval in milliseconds to wait between each retry of Kafka Topic message send."
        ),
        Range(0, int.MaxValue),
        DefaultValue(1000)
    ]
    public int MessageSendRetriesIntervalMs { get; set; } = 1000;

    [
        Description(
            "Maximum number of messages allowed on the inner producer queue. A value of 0 disables this limit."
        ),
        DefaultValue(100000)
    ]
    public int QueueBufferingMaxMessages { get; set; } = 100000;

    [
        Description("Maximum total message size sum allowed on the inner producer queue."),
        DefaultValue(1048576)
    ]
    public int QueueBufferingMaxKbytes { get; set; } = 1048576;

    [
        Description(
            "The threshold of outstanding not yet transmitted broker requests needed to backpressure the producer's message accumulator."
        ),
        DefaultValue(1)
    ]
    public int QueueBufferingBackpressureThreshold { get; set; } = 1;

    [
        Description(
            "Default Headers to send messages with, if the message"
                + " doesn't contain any Headers in its MetaData these Headers are used"
        ),
        DefaultValue(null)
    ]
    public Dictionary<string, object?>? Headers { get; set; } = null;

    [
        Description("Compression type to use before sending messages"),
        DefaultValue(CompressionType.None)
    ]
    public CompressionType CompressionType { get; set; } = CompressionType.None;

    [
        Description(
            $"Compression level for selected {nameof(CompressionType)} algorithm,"
                + $" higher values will result in better compression at the cost of more CPU usage."
        ),
        RangeIfAny(
            nameof(CompressionType),
            [CompressionType.Gzip, CompressionType.Lz4, CompressionType.Snappy],
            [-1, -1, -1],
            [9, 12, 0]
        )
    ]
    public int CompressionLevel { get; set; } = -1;

    // Bounds mirror librdkafka's `message.max.bytes` valid range (1000 .. 1000000000) as published in the
    // Confluent.Kafka CONFIGURATION.md; values outside this range are rejected by the producer at construction.
    [Range(1_000, 1_000_000_000)]
    [Description(
        "Maximum allowed Kafka message size in bytes (librdkafka `message.max.bytes`). "
            + "Valid range is 1000 to 1000000000; must not exceed broker/topic limits."
    )]
    [DefaultValue(1_000_000)]
    public int MessageMaxBytes { get; set; } = 1_000_000;
}
