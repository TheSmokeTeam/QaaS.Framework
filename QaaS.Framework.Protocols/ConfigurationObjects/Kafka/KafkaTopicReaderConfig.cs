using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Confluent.Kafka;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Kafka;

[PropertyComparison(
    nameof(HeartbeatIntervalMs),
    nameof(SessionTimeOutMs),
    PropertyComparisonOperator.LessThanOrEqual,
    ErrorMessage = $"{nameof(HeartbeatIntervalMs)} must be less than or equal to {nameof(SessionTimeOutMs)}."
)]
public record KafkaTopicReaderConfig : BaseKafkaTopicProtocolConfig, IReaderConfig, IValidatableObject
{
    [
        Description(
            "Offset persistence mode. PerMessage synchronously commits each received record, including when EnableAutoCommit=false. Batched disables native auto commit/store and commits received offsets at the batch limit, idle read, disconnect or revocation. It does not acknowledge downstream processing; uncommitted receipts can replay after a crash."
        ),
        DefaultValue(KafkaCommitMode.PerMessage)
    ]
    public KafkaCommitMode CommitMode { get; set; } = KafkaCommitMode.PerMessage;

    [
        Description(
            "Maximum received records between commits in Batched mode. No background timer is used."
        ),
        DefaultValue(1000),
        Range(1, int.MaxValue)
    ]
    public int CommitBatchSize { get; set; } = 1000;

    /// <summary>
    /// Read one partition without group assignment. The group id still identifies
    /// stored offsets. Only one reader may own this group and partition pair.
    /// </summary>
    [Range(0, int.MaxValue), DefaultValue(null),
     Description("Read just this partition without group balancing. Leave unset to subscribe to the topic. " +
                 "Use a separate group id or partition for each independent reader. In Batched mode, " +
                 "retry the same offset up to twice if a request expires in the local queue or the coordinator " +
                 "is loading, unavailable or has changed.")]
    public int? AssignedPartition { get; set; }

    /// <summary>Initial delay for retriable Kafka protocol requests on this consumer.</summary>
    [
        Range(1, 300_000),
        DefaultValue(null),
        Description(
            "Initial client retry backoff in milliseconds for Kafka protocol requests. " +
            "Longer delays may cover a coordinator change but also delay failures. Leave unset for the client default."
        )
    ]
    public int? RetryBackoffMs { get; set; }

    /// <summary>Maximum delay between native client retries, not a total request deadline.</summary>
    [
        Range(1, 300_000),
        DefaultValue(null),
        Description(
            "Maximum client retry backoff in milliseconds. Leave unset for the client default. " +
            "Allow time for all retries within the reader's poll interval."
        )
    ]
    public int? RetryBackoffMaxMs { get; set; }

    [Required, Description("Name of the topic to read messages from")]
    public string? TopicName { get; set; }

    [Required, Description("The group name to be used when reading messages")]
    public string? GroupId { get; set; }

    [
        Description(
            "Where the reader starts reading from in the topic when being created, latest means it starts "
                + "reading only messages received after it started reading, other options such as Earliest can be found online."
        ),
        DefaultValue(AutoOffsetReset.Latest)
    ]
    public AutoOffsetReset AutoOffsetReset { get; set; } = AutoOffsetReset.Latest;

    [
        Range(0, int.MaxValue),
        Description(
            "The maximum amount of time in milliseconds the reader can go without sending a heartbeat to the reader group coordinator before its considered dead"
        ),
        DefaultValue(9000)
    ]
    public int SessionTimeOutMs { get; set; } = 9000;

    [
        Description(
            "Whether the read mechanism will commit the offsets automatically and periodically in the background."
        ),
        DefaultValue(true)
    ]
    public bool EnableAutoCommit { get; set; } = true;

    [
        Range(0, int.MaxValue),
        Description("Group session keepalive heartbeat interval"),
        DefaultValue(1000)
    ]
    public int HeartbeatIntervalMs { get; set; } = 1000;

    [
        Description(
            "The name of a partition assignment strategy to use. The elected group leader will use a strategy "
                + "supported by all members of the group to assign partitions to group members. Options: [ "
                + "`CooperativeSticky` - Ensures that a reader retains its exsting partitions unless it fails,"
                + " providing stability in partition ownership` / "
                + "`Range` - Distributes partitions evenly across readers by assigning each reader a range of partitions / "
                + "`RoundRobin` - Assigns partitions to readers in a circular order, distributing them sequentially ] "
        ),
        DefaultValue(PartitionAssignmentStrategy.CooperativeSticky)
    ]
    public PartitionAssignmentStrategy PartitionAssignmentStrategy { get; set; } =
        PartitionAssignmentStrategy.CooperativeSticky;

    [
        Range(0, int.MaxValue),
        Description(
            "Maximum allowed time between calls to read messages for high-level"
                + " readers. If this interval is exceeded the reader is considered failed "
                + "and the group will rebalance in order to reassign the partitions to another"
                + " reader group member"
        ),
        DefaultValue(15000)
    ]
    public int MaxPollIntervalMs { get; set; } = 15000;

    [
        Range(0, int.MaxValue),
        Description(
            "Minimum number of bytes the broker responds with. If `FetchWaitMaxMs`"
                + " expires the accumulated data will be sent to the client regardless of this setting."
        ),
        DefaultValue(1)
    ]
    public int FetchMinBytes { get; set; } = 1;

    [
        Range(0, int.MaxValue),
        Description(
            "Maximum time the broker may wait to fill the Fetch response with `FetchMinBytes` of messages."
        ),
        DefaultValue(2000)
    ]
    public int FetchWaitMaxMs { get; set; } = 2000;

    [Range(500_000, 4_000_000)]
    [Description(
        "Maximum allowed Kafka message size in bytes. Must not exceed broker/topic limits."
    )]
    [DefaultValue(1_000_000)]
    public int MessageMaxBytes { get; set; } = 1_000_000;

    /// <summary>Checks the retry window when both client settings are specified.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) =>
        RetryBackoffMs > RetryBackoffMaxMs
            ?
            [
                new(
                    $"{nameof(RetryBackoffMs)} must be less than or equal to {nameof(RetryBackoffMaxMs)}.",
                    [nameof(RetryBackoffMs), nameof(RetryBackoffMaxMs)]
                ),
            ]
            : [];
}
