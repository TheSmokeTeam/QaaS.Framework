using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.Utils.S3Utils;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class StoragePayloadTests
{
    [TestCase(null)]
    [TestCase(0L)]
    [TestCase(2L)]
    [TestCase(5L)]
    [TestCase(8L)]
    [TestCase(long.MaxValue)]
    public void GetObject_UsesTheActualStreamEvenWhenTheListingSizeIsStale(long? size)
    {
        var bytes = new byte[] { 3, 0, 252, 255, 0 };
        var transport = new Mock<IAmazonS3>();
        transport
            .Setup(c => c.GetObjectAsync("bucket", "object", null, default))
            .ReturnsAsync(() => new GetObjectResponse { ResponseStream = new MemoryStream(bytes) });
        using var client = new S3Client(transport.Object, NullLogger.Instance, 1);
        var item = new S3Object { Key = "object", Size = size };
        var pair = client.GetObjectFromObjectMetadata(item, "bucket");
        Assert.That(pair.Key, Is.SameAs(item));
        Assert.That(pair.Value, Is.EqualTo(bytes));
        Assert.That(pair.Value, Is.Not.SameAs(bytes));
    }

    [Test]
    public void GetAllObjects_ConcurrentDownloads_KeepEachKeyAndPayloadTogether()
    {
        const int count = 120;
        var transport = new Mock<IAmazonS3>();
        transport
            .Setup(c => c.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), default))
            .ReturnsAsync(
                new ListObjectsV2Response
                {
                    IsTruncated = false,
                    S3Objects = Enumerable
                        .Range(0, count)
                        .Select(i => new S3Object { Key = i.ToString(), Size = 4 })
                        .ToList(),
                }
            );
        transport
            .Setup(c => c.GetObjectAsync("bucket", It.IsAny<string>(), null, default))
            .ReturnsAsync(
                (string _, string key, string? _, CancellationToken _) =>
                    new GetObjectResponse
                    {
                        ResponseStream = new MemoryStream(BitConverter.GetBytes(int.Parse(key))),
                    }
            );
        using var client = new S3Client(transport.Object, NullLogger.Instance, 1);
        var results = client
            .GetAllObjectsInS3BucketUnOrdered("bucket")
            .ToDictionary(p => p.Key.Key!, p => p.Value);
        Assert.That(results, Has.Count.EqualTo(count));
        foreach (var (key, value) in results)
            Assert.That(BitConverter.ToInt32(value!), Is.EqualTo(int.Parse(key)));
    }
}
