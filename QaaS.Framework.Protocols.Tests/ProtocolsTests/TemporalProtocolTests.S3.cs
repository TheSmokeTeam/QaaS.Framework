using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.Protocols.Utils.S3Utils;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Converters;
using Temporalio.Extensions.Aws.S3Driver;
using Temporalio.Extensions.Aws.S3Driver.AwsSdk;
using Temporalio.Worker;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

public partial class TemporalProtocolTests
{
    // Use disposable local services. The unique bucket keeps object counts independent of other tests.
    [TestCase(true, 3)]
    [TestCase(false, 2)]
    [Explicit("Requires standalone Temporal on 127.0.0.1:17233 and Moto S3 on 127.0.0.1:15020.")]
    public async Task LargeArgumentsRoundTrip(bool largeInput, int expectedObjects)
    {
        var bucket = "qaas-" + Guid.NewGuid().ToString("N");
        var storage = Storage with
        {
            ServiceURL = "http://127.0.0.1:15020",
            StorageBucket = bucket,
            Region = "us-east-1",
            ForcePathStyle = true,
        };
        var config = Config with
        {
            TargetHost = "127.0.0.1:17233",
            TaskQueue = bucket,
            ScheduleToCloseTimeoutMs = 30000,
            S3 = storage,
        };
        using var store = S3ClientFactory.Create(storage, storage.Region);
        await store.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        var driver = new S3StorageDriver(new AwsSdkS3StorageDriverClient(store), bucket);
        var client = await TemporalClient.ConnectAsync(
            new(config.TargetHost)
            {
                DataConverter = DataConverter.Default with
                {
                    ExternalStorage = new ExternalStorage(driver),
                },
            }
        );
        using var worker = new TemporalWorker(
            client,
            new TemporalWorkerOptions(bucket).AddActivity(Combine)
        );
        using var shutdown = new CancellationTokenSource();
        var run = worker.ExecuteAsync(shutdown.Token);
        try
        {
            const int size = 3 * 1024 * 1024;
            var input = new Document(new string('i', largeInput ? size : 8));
            var settings = new Document(new string('c', size));
            using var protocol = new TemporalProtocol(
                config,
                NullLogger.Instance,
                TimeSpan.FromSeconds(35)
            );
            var (sent, result) = protocol.Transact(
                new() { Body = new TemporalActivityArguments(input, settings) }
            );
            Assert.That(sent.Body, Is.SameAs(input));
            Assert.That(result!.Body, Is.EqualTo(input.Value + ":" + settings.Value));
            var objects = await store.ListObjectsV2Async(
                new ListObjectsV2Request { BucketName = bucket }
            );
            Assert.That(objects.KeyCount, Is.EqualTo(expectedObjects));
        }
        finally
        {
            await shutdown.CancelAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    public sealed record Document(string Value);

    [Activity("Echo")]
    public static string Combine(Document input, Document configuration) =>
        input.Value + ":" + configuration.Value;
}
