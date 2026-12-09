using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using Amazon.S3;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Configurations.CommonConfigurationObjects;
using QaaS.Framework.Protocols.ConfigurationObjects.Temporal;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.Protocols.Protocols.Factories;
using QaaS.Framework.Protocols.Utils.S3Utils;
using QaaS.Framework.SDK.Session;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.SessionDataObjects;
using QaaS.Framework.Serialization;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.Failure.V1;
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
    public void ExplicitRegionAllowsStorageConstructionAndDisposalWithoutNetworkAccess()
    {
        var config = Config with
        {
            S3 = new()
            {
                ServiceURL = "http://127.0.0.1:1",
                AccessKey = "local",
                SecretKey = "local",
                StorageBucket = "test",
                Region = "custom-signing-scope",
            },
        };
        var transactor = TransactorFactory.CreateTransactor(
            config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(1)
        );

        ((IDisposable)transactor).Dispose();

        Assert.Throws<ObjectDisposedException>(() => transactor.Transact(new()));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    [TestCase("two regions")]
    public void StorageRequiresAnExplicitSigningRegion(string? region)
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

    [TestCase(RpcException.StatusCode.Unavailable, true)]
    [TestCase(RpcException.StatusCode.DeadlineExceeded, true)]
    [TestCase(RpcException.StatusCode.Unknown, true)]
    [TestCase(RpcException.StatusCode.Unauthenticated, false)]
    public void StartRpcFailuresReportIdentityAndAcknowledgementStatus(
        RpcException.StatusCode status,
        bool uncertain
    )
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
            .ThrowsAsync(new RpcException(status, "sensitive contents", null));
        using var protocol = new TemporalProtocol(
            Config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(2),
            _ => client.Object
        );
        var ex = Assert.Throws<InvalidOperationException>(() =>
            protocol.Transact(new() { Body = "sensitive input" })
        )!;
        Assert.Multiple(() =>
        {
            Assert.That(
                ex.Message,
                Does.Contain("start failed")
                    .And.Contain(status.ToString())
                    .And.Contain(captured!.Id)
            );
            Assert.That(ex.ToString(), Does.Not.Contain("sensitive"));
            Assert.That(
                ex.Message.Contains("Start acknowledgement uncertain"),
                Is.EqualTo(uncertain)
            );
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
            _ => client.Object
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
            _ => client.Object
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

    [TestCase(null)]
    [TestCase("custom-signing-scope")]
    public void AwsClientUsesCallerEndpointAndOnlyTheExplicitSigningRegion(string? region)
    {
        var settings = new S3BucketConfig
        {
            AccessKey = "test",
            SecretKey = "test",
            StorageBucket = "test",
            ServiceURL = "http://127.0.0.1:9000",
            ForcePathStyle = false,
        };
        using var aws = S3ClientFactory.Create(settings, region);
        var options = (AmazonS3Config)aws.Config;
        var sibling = new AmazonS3Config
        {
            ServiceURL = settings.ServiceURL,
            ForcePathStyle = settings.ForcePathStyle,
        };
        Assert.Multiple(() =>
        {
            Assert.That(options.ServiceURL, Is.EqualTo(sibling.ServiceURL));
            Assert.That(options.ForcePathStyle, Is.EqualTo(sibling.ForcePathStyle));
            Assert.That(
                options.AuthenticationRegion,
                Is.EqualTo(region ?? sibling.AuthenticationRegion)
            );
        });
    }

    [TestCase("remote timeout", "remote activity timeout: ScheduleToClose")]
    [TestCase("worker failure", "remote activity application failure")]
    [TestCase("S3 object", "S3 storage: HTTP 404")]
    [TestCase("S3 credentials", "S3 storage: HTTP 403")]
    [TestCase("access denied", "service RPC: PermissionDenied")]
    [TestCase("remote failure", "remote activity failure")]
    [TestCase("conversion", "JsonException")]
    public async Task ResultFailuresRetainRunIdentityAndHidePayloads(
        string scenario,
        string expected
    )
    {
        const string sensitive = "private-payload-and-key";
        var remoteTimeout = new Failure
        {
            Message = sensitive,
            TimeoutFailureInfo = new() { TimeoutType = TimeoutType.ScheduleToClose },
        };
        var error = scenario switch
        {
            "remote timeout" => await DataConverter.Default.ToExceptionAsync(remoteTimeout),
            "worker failure" => new ApplicationFailureException(sensitive),
            "S3 object" => new InvalidOperationException(
                sensitive,
                new AmazonS3Exception(sensitive) { StatusCode = HttpStatusCode.NotFound }
            ),
            "S3 credentials" => new AmazonS3Exception(sensitive)
            {
                StatusCode = HttpStatusCode.Forbidden,
            },
            "access denied" => new RpcException(
                RpcException.StatusCode.PermissionDenied,
                sensitive,
                null
            ),
            "remote failure" => new ActivityFailedException(
                new InvalidOperationException(sensitive)
            ),
            _ => new JsonException(sensitive),
        };
        var client = new Mock<ITemporalClient>();
        var handle = new Mock<ActivityHandle>(client.Object, "activity", "accepted-run");
        handle.Setup(h => h.GetResultAsync<IRawValue?>(It.IsAny<RpcOptions>())).ThrowsAsync(error);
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
            TimeSpan.FromSeconds(5),
            _ => client.Object
        );
        var failure = Assert.Throws<InvalidOperationException>(() =>
            protocol.Transact(new() { Body = sensitive })
        )!;
        Assert.That(
            failure.Message,
            Does.Contain("result failed").And.Contain(expected).And.Contain("RunId=accepted-run")
        );
        Assert.That(failure.ToString(), Does.Not.Contain(sensitive));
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
    public async Task ExpiredStartAcknowledgementIsNeverPolledOrReplayed()
    {
        var pending = new TaskCompletionSource<ActivityHandle>();
        var client = new Mock<ITemporalClient>();
        StartActivityOptions? sent = null;
        client
            .Setup(c =>
                c.StartActivityAsync(
                    "Echo",
                    It.IsAny<IReadOnlyCollection<object?>>(),
                    It.IsAny<StartActivityOptions>()
                )
            )
            .Callback<string, IReadOnlyCollection<object?>, StartActivityOptions>(
                (_, _, options) => sent = options
            )
            .Returns(pending.Task);
        using var protocol = new TemporalProtocol(
            Config,
            NullLogger.Instance,
            TimeSpan.FromMilliseconds(100),
            _ => client.Object
        );
        var timeout = Assert.ThrowsAsync<TimeoutException>(async () =>
            await Task.Run(() => protocol.Transact(new())).WaitAsync(TimeSpan.FromSeconds(5))
        )!;
        Assert.That(
            timeout.Message,
            Does.Contain("start acknowledgement").And.Contain(sent!.Id).And.Contain("RunId=unknown")
        );
        protocol.Dispose();
        var handle = new Mock<ActivityHandle>(client.Object, sent!.Id, "late-run");
        pending.SetResult(handle.Object);
        await pending.Task;
        handle.Verify(h => h.GetResultAsync<IRawValue?>(It.IsAny<RpcOptions>()), Times.Never);
        client.Verify(
            c =>
                c.StartActivityAsync(
                    "Echo",
                    It.IsAny<IReadOnlyCollection<object?>>(),
                    It.IsAny<StartActivityOptions>()
                ),
            Times.Once
        );
        Assert.Throws<ObjectDisposedException>(() => protocol.Transact(new()));
    }

    [TestCase(null)]
    [TestCase("unknown/encoding")]
    [TestCase("json/plain")]
    public void InvalidPayloadFailsDuringDecodeWithoutExposingTheBody(string? encoding)
    {
        var payload = new Payload { Data = ByteString.CopyFromUtf8("private-result") };
        if (encoding != null)
            payload.Metadata["encoding"] = ByteString.CopyFromUtf8(encoding);
        var client = new Mock<ITemporalClient>();
        var handle = new Mock<ActivityHandle>(client.Object, "id", "run");
        handle
            .Setup(h => h.GetResultAsync<IRawValue?>(It.IsAny<RpcOptions>()))
            .ReturnsAsync(new RawValue(payload));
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
            TimeSpan.FromSeconds(5),
            _ => client.Object
        );
        var failure = Assert.Throws<InvalidOperationException>(() => protocol.Transact(new()))!;
        Assert.That(failure.Message, Does.Contain("decode failed").And.Contain("RunId=run"));
        Assert.That(failure.ToString(), Does.Not.Contain("private-result"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ClientCreationFailurePreservesTheCauseWithOrWithoutStorage(bool useStorage)
    {
        var config = Config with
        {
            S3 = useStorage
                ? new TemporalS3Config
                {
                    StorageBucket = "activities",
                    Region = "custom-signing-scope",
                    ServiceURL = "http://127.0.0.1:1",
                    AccessKey = "fixture",
                    SecretKey = "fixture",
                }
                : null,
        };
        var expected = new InvalidOperationException("Local client initialization failed.");
        var error = Assert.Throws<InvalidOperationException>(() =>
            new TemporalProtocol(
                config,
                NullLogger.Instance,
                TimeSpan.FromSeconds(1),
                options =>
                {
                    Assert.That(options.TargetHost, Is.EqualTo(config.TargetHost));
                    Assert.That(options.Namespace, Is.EqualTo(config.Namespace));
                    Assert.That(
                        options.DataConverter.ExternalStorage != null,
                        Is.EqualTo(useStorage)
                    );
                    throw expected;
                }
            )
        );
        Assert.That(error, Is.SameAs(expected));
    }

    [Test]
    public void ALocalStartConversionFailureIsReportedAsAStartFailure()
    {
        var client = new Mock<ITemporalClient>();
        client
            .Setup(c =>
                c.StartActivityAsync(
                    "Echo",
                    It.IsAny<IReadOnlyCollection<object?>>(),
                    It.IsAny<StartActivityOptions>()
                )
            )
            .ThrowsAsync(new JsonException("private-malformed-input"));
        using var protocol = new TemporalProtocol(
            Config,
            NullLogger.Instance,
            TimeSpan.FromSeconds(1),
            _ => client.Object
        );
        var error = Assert.Throws<InvalidOperationException>(() => protocol.Transact(new()))!;
        Assert.That(
            error.Message,
            Does.Contain("start failed")
                .And.Contain("JsonException")
                .And.Not.Contain("acknowledgement uncertain")
        );
        Assert.That(error.ToString(), Does.Not.Contain("private-malformed-input"));
    }

    [Test]
    public void MixedNestedJsonSurvivesTheNativeResultAndSessionStorage()
    {
        var body = new object?[] { true, 3.5, null, new { values = new[] { "x", "y" } } };
        var raw = new RawValue(DataConverter.Default.PayloadConverter.ToPayload(body));
        var client = new Mock<ITemporalClient>();
        var handle = new Mock<ActivityHandle>(client.Object, "id", "run");
        handle.Setup(h => h.GetResultAsync<IRawValue?>(It.IsAny<RpcOptions>())).ReturnsAsync(raw);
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
            TimeSpan.FromSeconds(1),
            _ => client.Object
        );
        var (input, output) = protocol.Transact(new() { Body = body });
        Assert.That(input.Body, Is.SameAs(body));
        Assert.That(input.MetaData!.Temporal, Is.EqualTo(output!.MetaData!.Temporal));
        var session = new SessionData
        {
            Outputs =
            [
                new()
                {
                    Name = "echo",
                    SerializationType = protocol.GetOutputCommunicationSerializationType(),
                    Data = [output],
                },
            ],
        };
        var restored = SessionDataSerialization.DeserializeSessionData(
            SessionDataSerialization.SerializeSessionData(session)
        );
        var json = (JsonElement)restored.Outputs!.Single().Data.Single().Body!;
        Assert.Multiple(() =>
        {
            Assert.That(json[0].GetBoolean(), Is.True);
            Assert.That(json[1].GetDouble(), Is.EqualTo(3.5));
            Assert.That(json[2].ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(json[3].GetProperty("values")[1].GetString(), Is.EqualTo("y"));
        });
    }
}
