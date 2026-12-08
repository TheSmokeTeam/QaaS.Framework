using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

using QaaS.Framework.Protocols.ConfigurationObjects;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

public record TemporalTransactorConfig : ITransactorConfig, IValidatableObject
{
    [Required, Description("Temporal server endpoint, for example localhost:7233.")]
    public string? Endpoint { get; set; }

    [Required, Description("Temporal namespace containing the standalone Activity.")]
    public string? Namespace { get; set; }

    [Required, Description("Temporal task queue polled by the Activity worker.")]
    public string? TaskQueue { get; set; }

    [Required, Description("Registered Temporal standalone Activity name.")]
    public string? ActivityName { get; set; }

    [Required, Range(1, int.MaxValue), Description("Maximum total remote Activity lifetime, including queueing and retries.")]
    public int ScheduleToCloseTimeoutMs { get; set; }

    [Range(1, int.MaxValue), Description("Maximum duration of one remote Activity attempt.")]
    public int? StartToCloseTimeoutMs { get; set; }

    [Range(1, int.MaxValue), Description("Maximum time a remote Activity may wait for a worker to start it.")]
    public int? ScheduleToStartTimeoutMs { get; set; }

    [Description("Optional Temporal API-key or mTLS authentication configuration.")]
    public TemporalAuthenticationConfig? Authentication { get; set; }

    [Required, Description("S3 external-storage configuration used by Temporal's data converter.")]
    public TemporalS3Config? S3 { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Authentication is not null)
        {
            var hasApiKey = !string.IsNullOrWhiteSpace(Authentication.ApiKey);
            var hasCertificate = !string.IsNullOrWhiteSpace(Authentication.ClientCertificatePath);
            var hasPrivateKey = !string.IsNullOrWhiteSpace(Authentication.ClientPrivateKeyPath);

            if (hasApiKey && (hasCertificate || hasPrivateKey))
            {
                yield return new ValidationResult(
                    "Temporal authentication modes are mutually exclusive.",
                    [nameof(Authentication)]
                );
            }

            if (hasCertificate != hasPrivateKey)
            {
                yield return new ValidationResult(
                    "Temporal mTLS authentication requires both the client certificate and private key paths.",
                    [nameof(Authentication)]
                );
            }
        }

        if (StartToCloseTimeoutMs is { } startToClose && startToClose > ScheduleToCloseTimeoutMs)
        {
            yield return new ValidationResult(
                "StartToCloseTimeoutMs cannot exceed ScheduleToCloseTimeoutMs.",
                [nameof(StartToCloseTimeoutMs), nameof(ScheduleToCloseTimeoutMs)]
            );
        }

        if (ScheduleToStartTimeoutMs is { } scheduleToStart && scheduleToStart > ScheduleToCloseTimeoutMs)
        {
            yield return new ValidationResult(
                "ScheduleToStartTimeoutMs cannot exceed ScheduleToCloseTimeoutMs.",
                [nameof(ScheduleToStartTimeoutMs), nameof(ScheduleToCloseTimeoutMs)]
            );
        }

        if (S3 is not null && string.IsNullOrWhiteSpace(S3.Bucket))
        {
            yield return new ValidationResult(
                "Temporal S3 configuration requires a bucket.",
                [nameof(S3)]
            );
        }
    }
}
