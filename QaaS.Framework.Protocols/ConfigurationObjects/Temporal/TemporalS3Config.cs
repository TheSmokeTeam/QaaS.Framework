using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Temporal;

public record TemporalS3Config
{
    [Required, Description("S3 bucket used by Temporal external storage.")]
    public string? Bucket { get; set; }

    [Description("AWS region used by the S3 client. The default AWS region chain is used when omitted.")]
    public string? Region { get; set; }

    [Url, Description("Optional S3-compatible service endpoint, such as a MinIO URL.")]
    public string? ServiceUrl { get; set; }

    [Description("Use path-style S3 addressing, which is commonly required by local S3-compatible services.")]
    [DefaultValue(false)]
    public bool ForcePathStyle { get; set; }
}
