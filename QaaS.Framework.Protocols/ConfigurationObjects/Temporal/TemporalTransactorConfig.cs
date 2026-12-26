using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CommonConfigurationObjects;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

/// <summary>Starts one named standalone activity per transaction input and waits for its result.</summary>
/// <remarks>The customer worker must register the activity and poll the configured queue in the same namespace.</remarks>
public record TemporalTransactorConfig : ITransactorConfig, IValidatableObject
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

    /// <summary>Gets or sets the exact name of the source supplying one shared second argument.</summary>
    /// <remarks>Runner reads the source once per action and excludes it from primary inputs.
    /// Omit this setting for activities that take only the input body.</remarks>
    [
        MinLength(1),
        RegularExpression(@"^[\s\S]*\S[\s\S]*$"),
        Description("Name of a source yielding one configuration item. Each activity receives (input, configuration).")
    ]
    public string? ConfigurationDataSource { get; set; }

    /// <summary>Gets or sets the maximum time from scheduling until the activity reaches a final outcome.</summary>
    /// <remarks>Temporal enforces this budget across queueing and retries. Runner applies its own local wait timeout.</remarks>
    [
        Required,
        Range(1, int.MaxValue),
        Description("Remote timeout in milliseconds, including queueing and retries.")
    ]
    public int? ScheduleToCloseTimeoutMs { get; set; }

    /// <summary>Gets or sets whether to use TLS with hostname verification and system trust by default.</summary>
    [
        DefaultValue(false),
        Description("Enable TLS for the Temporal connection. Defaults to plaintext.")
    ]
    public bool Tls { get; set; }

    /// <summary>Gets or sets PEM files for a private trust bundle or a mutual TLS client identity.</summary>
    [Description("Optional PEM files for custom trust and mutual TLS. Requires Tls to be enabled.")]
    public TemporalTlsCertificatesConfig? TlsCertificates { get; set; }

    /// <summary>Gets or sets the external storage configuration used for large arguments and results.</summary>
    /// <remarks>The worker needs a compatible Temporal data converter and read/write access to the same bucket.</remarks>
    [Description("Optional external payload storage shared with the worker.")]
    public TemporalS3Config? S3 { get; set; }

    /// <summary>Prevents certificate settings from being ignored on a plaintext connection.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) =>
        !Tls && TlsCertificates != null
            ?
            [
                new(
                    "Temporal TlsCertificates requires Tls to be enabled.",
                    [nameof(TlsCertificates), nameof(Tls)]
                ),
            ]
            : [];
}

/// <summary>Configures the S3 client used by Temporal to offload and retrieve large payloads.</summary>
public record TemporalS3Config : S3BucketConfig
{
    /// <summary>Gets or sets an explicit AWS signing region for the configured S3 endpoint.</summary>
    /// <remarks>Required when external storage is configured. The client signs requests with this value.</remarks>
    [
        Required,
        MinLength(1),
        RegularExpression(@"^\S+$"),
        Description("Required signing region for the Temporal S3 endpoint.")
    ]
    public string? Region { get; set; }
}
