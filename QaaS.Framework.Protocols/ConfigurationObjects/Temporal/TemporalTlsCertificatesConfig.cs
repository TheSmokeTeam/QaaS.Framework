using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

/// <summary>Supplies PEM files for an optional private trust bundle or a mutual TLS client identity.</summary>
public class TemporalTlsCertificatesConfig : IValidatableObject
{
    /// <summary>Gets or sets the PEM trust bundle. Omitting it selects the SDK system trust anchors.</summary>
    [Description("Optional PEM file containing trusted server root certificates.")]
    public string? ServerRootCaPath { get; set; }

    /// <summary>Gets or sets the PEM client certificate chain sent during mutual TLS authentication.</summary>
    [Description("PEM client certificate chain. Requires ClientPrivateKeyPath.")]
    public string? ClientCertificatePath { get; set; }

    /// <summary>Gets or sets the PEM private key matching the client certificate.</summary>
    [Description("PEM client private key. Requires ClientCertificatePath.")]
    public string? ClientPrivateKeyPath { get; set; }

    /// <summary>Requires a certificate and a private key together when configuring a client identity.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) =>
        (ClientCertificatePath == null) == (ClientPrivateKeyPath == null)
            ? []
            :
            [
                new(
                    "Temporal TLS ClientCertificatePath and ClientPrivateKeyPath must be supplied together.",
                    [nameof(ClientCertificatePath), nameof(ClientPrivateKeyPath)]
                ),
            ];
}
