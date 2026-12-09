using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CommonConfigurationObjects;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

/// <summary>Invokes one registered standalone Temporal activity per input.</summary>
public record TemporalTransactorConfig : ITransactorConfig
{
    [Required, Description("Temporal service address, including port.")]
    public string? TargetHost { get; set; }

    [Required, Description("Temporal namespace containing the activity.")]
    public string? Namespace { get; set; }

    [Required, Description("Task queue polled by the customer worker.")]
    public string? TaskQueue { get; set; }

    [Required, Description("Registered activity name.")]
    public string? ActivityName { get; set; }

    [
        Required,
        Range(1, int.MaxValue),
        Description("Remote timeout in milliseconds, including queueing and retries.")
    ]
    public int? ScheduleToCloseTimeoutMs { get; set; }

    [Description("Optional external payload storage shared with the worker.")]
    public TemporalS3Config? S3 { get; set; }
}

/// <summary>S3 storage for Temporal's external payload converter.</summary>
public record TemporalS3Config : S3BucketConfig
{
    [
        MinLength(1),
        RegularExpression(@"^\S+$"),
        Description("AWS signing region for this endpoint."),
        DefaultValue("us-east-1")
    ]
    public string Region { get; set; } = "us-east-1";
}
