using Amazon.S3;
using QaaS.Framework.Configurations.CommonConfigurationObjects;

namespace QaaS.Framework.Protocols.Utils.S3Utils;

/// <summary>Builds the AWS SDK client used by QaaS S3 actions and Temporal external storage.</summary>
internal static class S3ClientFactory
{
    /// <summary>Creates an action-owned AWS client with the configured QaaS endpoint and credentials.</summary>
    internal static AmazonS3Client Create(S3BucketConfig config, string? signingRegion = null)
    {
        var options = new AmazonS3Config
        {
            ServiceURL = config.ServiceURL,
            ForcePathStyle = config.ForcePathStyle,
        };
        if (signingRegion != null)
            options.AuthenticationRegion = signingRegion;
        return new AmazonS3Client(config.AccessKey, config.SecretKey, options);
    }
}
