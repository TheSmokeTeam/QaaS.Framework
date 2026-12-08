using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class TemporalConfigurationTests
{
    private static (bool IsValid, List<ValidationResult> Results) Validate(object value)
    {
        var results = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(
            value,
            new ValidationContext(value),
            results,
            validateAllProperties: true
        );
        return (isValid, results);
    }

    private static TemporalTransactorConfig ValidConfig() => new()
    {
        Endpoint = "localhost:7233",
        Namespace = "default",
        TaskQueue = "qaas",
        ActivityName = "ProcessRequest",
        ScheduleToCloseTimeoutMs = 120_000,
        Authentication = new TemporalAuthenticationConfig { ApiKey = "api-key" },
        S3 = new TemporalS3Config
        {
            Bucket = "temporal-payloads",
            Region = "us-east-1",
        },
    };

    [Test]
    public void ValidConfiguration_PassesValidation_AndUsesExpectedDefaults()
    {
        var config = ValidConfig();

        Assert.Multiple(() =>
        {
            Assert.That(Validate(config).IsValid, Is.True);
            Assert.That(config.S3!.ForcePathStyle, Is.False);
            Assert.That(config.StartToCloseTimeoutMs, Is.Null);
            Assert.That(config.ScheduleToStartTimeoutMs, Is.Null);
        });
    }

    [Test]
    public void Configuration_RequiresConnectionActivityRemoteTimeoutAndS3Bucket()
    {
        var result = Validate(new TemporalTransactorConfig());

        Assert.That(result.IsValid, Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(result.Results.Any(x => x.MemberNames.Contains(nameof(TemporalTransactorConfig.Endpoint))), Is.True);
            Assert.That(result.Results.Any(x => x.MemberNames.Contains(nameof(TemporalTransactorConfig.Namespace))), Is.True);
            Assert.That(result.Results.Any(x => x.MemberNames.Contains(nameof(TemporalTransactorConfig.TaskQueue))), Is.True);
            Assert.That(result.Results.Any(x => x.MemberNames.Contains(nameof(TemporalTransactorConfig.ActivityName))), Is.True);
            Assert.That(result.Results.Any(x => x.MemberNames.Contains(nameof(TemporalTransactorConfig.ScheduleToCloseTimeoutMs))), Is.True);
            Assert.That(result.Results.Any(x => x.MemberNames.Contains(nameof(TemporalTransactorConfig.S3))), Is.True);
        });
    }

    [Test]
    public void Configuration_RejectsAmbiguousAuthenticationAndInvalidTimeoutOrdering()
    {
        var config = ValidConfig();
        config.Authentication = new TemporalAuthenticationConfig
        {
            ApiKey = "api-key",
            ClientCertificatePath = "client.crt",
            ClientPrivateKeyPath = "client.key",
        };
        config.StartToCloseTimeoutMs = 120_001;
        config.ScheduleToStartTimeoutMs = 120_001;

        var result = Validate(config);

        Assert.That(result.IsValid, Is.False);
        Assert.That(result.Results.Any(x => x.ErrorMessage?.Contains("authentication", StringComparison.OrdinalIgnoreCase) == true), Is.True);
    }

    [Test]
    public void Configuration_RejectsIncompleteMutualTls()
    {
        var config = ValidConfig() with
        {
            Authentication = new TemporalAuthenticationConfig
            {
                ClientCertificatePath = "client.crt",
            },
        };

        var result = Validate(config);

        Assert.That(result.IsValid, Is.False);
        Assert.That(result.Results.Any(x => x.ErrorMessage?.Contains("certificate", StringComparison.OrdinalIgnoreCase) == true), Is.True);
    }

    [Test]
    public void Configuration_RejectsS3WithoutBucket()
    {
        var config = ValidConfig() with { S3 = new TemporalS3Config() };

        var result = Validate(config);

        Assert.That(result.IsValid, Is.False);
        Assert.That(result.Results.Any(x => x.ErrorMessage?.Contains("bucket", StringComparison.OrdinalIgnoreCase) == true), Is.True);
    }
}
