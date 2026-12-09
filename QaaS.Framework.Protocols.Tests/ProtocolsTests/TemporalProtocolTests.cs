using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Temporal;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.Protocols.Protocols.Factories;
using QaaS.Framework.SDK.Session;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.SessionDataObjects;
using QaaS.Framework.Serialization;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Converters;
using Temporalio.Exceptions;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

public class TemporalProtocolTests
{
    private static TemporalTransactorConfig Config =>
        new()
        {
            TargetHost = "127.0.0.1:1",
            Namespace = "default",
            TaskQueue = "test",
            ActivityName = "Echo",
            ScheduleToCloseTimeoutMs = 3000,
        };

    [Test]
    public void FactoryBuildsWithoutContactingTheWorker()
    {
        var transactor = TransactorFactory.CreateTransactor(
            Config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(1)
        );
        using var owner = (IDisposable)transactor;
        Assert.That(
            transactor.GetOutputCommunicationSerializationType(),
            Is.EqualTo(SerializationType.Json)
        );
    }

    [Test]
    public void ReportAndStorageRoundTripMixedNativeBodiesOnBothChannels()
    {
        using var protocol = new TemporalProtocol(
            Config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(1)
        );
        var bodies = new object?[]
        {
            "text",
            new byte[] { 0, 128, 255 },
            null,
            JsonSerializer.SerializeToElement(new { answer = 42 }),
        };
        var items = bodies
            .Select(
                (body, index) =>
                    new DetailedData<object>
                    {
                        Body = body,
                        MetaData = new()
                        {
                            IoMatchIndex = index,
                            Temporal = new("id-" + index, "run-" + index),
                        },
                    }
            )
            .ToList();
        var session = new SessionData
        {
            Name = "activity",
            Inputs =
            [
                new()
                {
                    Name = "echo",
                    SerializationType = protocol.GetInputCommunicationSerializationType(),
                    Data = items,
                },
            ],
            Outputs =
            [
                new()
                {
                    Name = "echo",
                    SerializationType = protocol.GetOutputCommunicationSerializationType(),
                    Data = items,
                },
            ],
        };
        var restored = SessionDataSerialization.DeserializeSessionData(
            SessionDataSerialization.SerializeSessionData(session)
        );
        foreach (var channel in restored.Inputs!.Concat(restored.Outputs!))
        {
            var values = channel.Data.ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(values.Length, Is.EqualTo(4));
                Assert.That(values[0].Body, Is.EqualTo("text"));
                Assert.That(values[1].Body, Is.EqualTo(bodies[1]));
                Assert.That(values[2].Body, Is.Null);
                Assert.That(
                    ((JsonElement)values[3].Body!).GetProperty("answer").GetInt32(),
                    Is.EqualTo(42)
                );
                Assert.That(values[3].MetaData!.Temporal!.RunId, Is.EqualTo("run-3"));
            });
        }
    }

    [Test]
    public void RegionIsOptionalAndDefaultsToUsEast1()
    {
        var s3 = new TemporalS3Config
        {
            ServiceURL = "http://127.0.0.1:9000",
            AccessKey = "local",
            SecretKey = "local",
            StorageBucket = "test",
        };
        var property = typeof(TemporalS3Config).GetProperty(nameof(TemporalS3Config.Region))!;
        Assert.That(property.IsDefined(typeof(RequiredAttribute), inherit: true), Is.False);
        Assert.That(s3.Region, Is.EqualTo("us-east-1"));
        using var protocol = new TemporalProtocol(
            Config with
            {
                S3 = s3,
            },
            NullLogger.Instance,
            TimeSpan.FromSeconds(1)
        );
    }

    [TestCase("")]
    [TestCase("  ")]
    public void ExplicitBlankRegionFailsAtConstruction(string region)
    {
        var config = Config with
        {
            S3 = new()
            {
                ServiceURL = "http://127.0.0.1:9000",
                AccessKey = "local",
                SecretKey = "local",
                StorageBucket = "test",
                Region = region,
            },
        };
        var error = Assert.Throws<ValidationException>(() =>
            TransactorFactory.CreateTransactor(config, NullLogger.Instance, TimeSpan.FromSeconds(1))
        );
        Assert.That(error!.Message, Does.Contain(nameof(TemporalS3Config.Region)));
    }

    [TestCase("queue")]
    [TestCase("name")]
    [TestCase("host")]
    [TestCase("namespace")]
    [TestCase("remote timeout")]
    [TestCase("S3 bucket")]
    public void InvalidConfigurationFailsAtConstruction(string invalid)
    {
        var config = Config;
        switch (invalid)
        {
            case "queue":
                config.TaskQueue = " ";
                break;
            case "name":
                config.ActivityName = null;
                break;
            case "host":
                config.TargetHost = null;
                break;
            case "namespace":
                config.Namespace = "";
                break;
            case "remote timeout":
                config.ScheduleToCloseTimeoutMs = 0;
                break;
            case "S3 bucket":
                config.S3 = new();
                break;
        }
        Assert.Throws<ValidationException>(() =>
            TransactorFactory.CreateTransactor(config, NullLogger.Instance, TimeSpan.FromSeconds(1))
        );
    }

    [Test]
    public void ZeroLocalBudgetFailsAtConstruction() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TransactorFactory.CreateTransactor(Config, NullLogger.Instance, TimeSpan.Zero)
        );

    [Test]
    public void AmbiguousAcknowledgementReportsIdWithoutRetryingOrLoggingPayload()
    {
        var client = new Mock<ITemporalClient>();
        StartActivityOptions? captured = null;
        client
            .Setup(c =>
                c.StartActivityAsync(
                    "Echo",
                    It.IsAny<IReadOnlyCollection<object?>>(),
                    It.IsAny<StartActivityOptions>()
                )
            )
            .Callback<string, IReadOnlyCollection<object?>, StartActivityOptions>(
                (_, _, opts) => captured = opts
            )
            .ThrowsAsync(
                new RpcException(RpcException.StatusCode.Unavailable, "sensitive contents", null)
            );
        using var protocol = new TemporalProtocol(
            Config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(2),
            client.Object
        );
        var ex = Assert.Throws<InvalidOperationException>(() =>
            protocol.Transact(new() { Body = "sensitive input" })
        )!;
        Assert.Multiple(() =>
        {
            Assert.That(
                ex.Message,
                Does.Contain("start failed").And.Contain("Unavailable").And.Contain(captured!.Id)
            );
            Assert.That(ex.ToString(), Does.Not.Contain("sensitive"));
            Assert.That(captured!.IdReusePolicy, Is.EqualTo(ActivityIdReusePolicy.RejectDuplicate));
            Assert.That(captured.Rpc!.Retry, Is.False);
        });
        client.Verify(
            c =>
                c.StartActivityAsync(
                    "Echo",
                    It.IsAny<IReadOnlyCollection<object?>>(),
                    It.IsAny<StartActivityOptions>()
                ),
            Times.Once
        );
    }

    [Test]
    public void RepeatsKeepOneArrayArgumentAndDistinctIdsAndReturnNullBody()
    {
        var client = new Mock<ITemporalClient>();
        var input = new Data<object>
        {
            Body = new[] { 10, 20 },
            MetaData = new() { IoMatchIndex = 7 },
        };
        var ids = new List<string>();
        client
            .Setup(c =>
                c.StartActivityAsync(
                    "Echo",
                    It.IsAny<IReadOnlyCollection<object?>>(),
                    It.IsAny<StartActivityOptions>()
                )
            )
            .Returns<string, IReadOnlyCollection<object?>, StartActivityOptions>(
                (_, args, opts) =>
                {
                    Assert.That(args.Single(), Is.SameAs(input.Body));
                    ids.Add(opts.Id!);
                    var handle = new Mock<ActivityHandle>(client.Object, opts.Id, "accepted-run");
                    handle
                        .Setup(h => h.GetResultAsync<IRawValue?>(It.IsAny<RpcOptions>()))
                        .ReturnsAsync((IRawValue?)null);
                    return Task.FromResult(handle.Object);
                }
            );
        using var protocol = new TemporalProtocol(
            Config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(2),
            client.Object
        );
        for (var i = 0; i < 2; i++)
        {
            var (request, response) = protocol.Transact(input);
            Assert.Multiple(() =>
            {
                Assert.That(request.Body, Is.SameAs(input.Body));
                Assert.That(request.MetaData!.IoMatchIndex, Is.EqualTo(7));
                Assert.That(response, Is.Not.Null);
                Assert.That(response!.Body, Is.Null);
                Assert.That(response.MetaData!.Temporal!.ActivityId, Is.EqualTo(ids[i]));
                Assert.That(response.MetaData.Temporal.RunId, Is.EqualTo("accepted-run"));
                Assert.That(request.Timestamp, Is.LessThanOrEqualTo(response.Timestamp));
            });
        }
        Assert.That(ids.Distinct().Count(), Is.EqualTo(2));
    }

    [Test]
    public void SupportedResultsUseTheirSdkPayloadEncoding()
    {
        object? RoundTrip(object? value) =>
            TemporalProtocol.Decode(
                new RawValue(DataConverter.Default.PayloadConverter.ToPayload(value))
            );
        Assert.Multiple(() =>
        {
            Assert.That(RoundTrip("plain"), Is.EqualTo("plain"));
            Assert.That(RoundTrip(new byte[] { 0, 255 }), Is.EqualTo(new byte[] { 0, 255 }));
            Assert.That(RoundTrip(null), Is.Null);
            Assert.That(
                ((JsonElement)RoundTrip(new { Id = 42 })!).GetProperty("Id").GetInt32(),
                Is.EqualTo(42)
            );
        });
    }

    [Test]
    public async Task DisposingAnActiveTransactionInterruptsOnlyTheLocalWait()
    {
        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Mock<ITemporalClient>();
        var handle = new Mock<ActivityHandle>(client.Object, "id", "run");
        handle
            .Setup(h => h.GetResultAsync<IRawValue?>(It.IsAny<RpcOptions>()))
            .Returns<RpcOptions>(async rpc =>
            {
                polling.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, rpc.CancellationToken!.Value);
                return null;
            });
        client
            .Setup(c =>
                c.StartActivityAsync(
                    "Echo",
                    It.IsAny<IReadOnlyCollection<object?>>(),
                    It.IsAny<StartActivityOptions>()
                )
            )
            .ReturnsAsync(handle.Object);
        using var protocol = new TemporalProtocol(
            Config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(30),
            client.Object
        );
        var invocation = Task.Run(() => protocol.Transact(new()));
        await polling.Task.WaitAsync(TimeSpan.FromSeconds(5));
        protocol.Dispose();
        var ex = Assert.ThrowsAsync<TimeoutException>(async () =>
            await invocation.WaitAsync(TimeSpan.FromSeconds(2))
        );
        Assert.That(
            ex!.Message,
            Does.Contain("local shutdown interrupted result").And.Contain("RunId=run")
        );
        handle.Verify(h => h.CancelAsync(It.IsAny<ActivityCancelOptions>()), Times.Never);
    }
}
