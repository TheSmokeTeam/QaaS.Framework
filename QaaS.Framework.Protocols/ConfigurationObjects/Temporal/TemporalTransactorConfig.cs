using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CommonConfigurationObjects;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

/// <summary>Starts one named standalone activity per transaction input and waits for its result.</summary>
/// <remarks>The customer worker must register the activity and poll the configured queue in the same namespace.</remarks>
public record TemporalTransactorConfig : ITransactorConfig
{
    /// <summary>Gets or sets the Temporal service address in host:port form.</summary>
    [Required, Description("Temporal service address, including port.")]
    public string? TargetHost { get; set; }

    /// <summary>Gets or sets the namespace in which the worker polls.</summary>
    [Required, Description("Temporal namespace containing the activity.")]
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the worker task queue to which Temporal dispatches the activity.</summary>
    [Required, Description("Task queue polled by the customer worker.")]
    public string? TaskQueue { get; set; }

    /// <summary>Gets or sets the activity name as registered by the worker.</summary>
    [Required, Description("Registered activity name.")]
    public string? ActivityName { get; set; }

    /// <summary>Gets or sets the maximum time from scheduling until the activity reaches a final outcome.</summary>
    /// <remarks>Temporal enforces this budget across queueing and retries. Runner applies its own local wait timeout.</remarks>
    [
        Required,
        Range(1, int.MaxValue),
        Description("Remote timeout in milliseconds, including queueing and retries.")
    ]
    public int? ScheduleToCloseTimeoutMs { get; set; }

    /// <summary>Gets or sets the external storage configuration used for large arguments and results.</summary>
    /// <remarks>The worker needs a compatible Temporal data converter and read/write access to the same bucket.</remarks>
    [Description("Optional external payload storage shared with the worker.")]
    public TemporalS3Config? S3 { get; set; }
}

/// <summary>Configures the S3 client used by Temporal to offload and retrieve large payloads.</summary>
public record TemporalS3Config : S3BucketConfig
{
    /// <summary>Gets or sets an explicit AWS signing region for the configured S3 endpoint.</summary>
    /// <remarks>Omitting this value leaves region resolution to the AWS SDK, as with the other QaaS S3 protocols.</remarks>
    [
        MinLength(1),
        RegularExpression(@"^\S+$"),
        Description(
            "Optional signing region for this endpoint. When omitted, the AWS SDK resolves signing as for other QaaS S3 actions."
        )
    ]
    public string? Region { get; set; }
}
