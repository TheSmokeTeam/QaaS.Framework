using System.ComponentModel;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

public record TemporalAuthenticationConfig
{
    [Description("Temporal API key. Mutually exclusive with mTLS certificate and private key.")]
    public string? ApiKey { get; set; }

    [Description("Path to the Temporal mTLS client certificate.")]
    public string? ClientCertificatePath { get; set; }

    [Description("Path to the Temporal mTLS client private key.")]
    public string? ClientPrivateKeyPath { get; set; }
}
