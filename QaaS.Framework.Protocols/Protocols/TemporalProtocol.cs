using Amazon;
using Amazon.S3;
using Microsoft.Extensions.Logging;
using Temporalio.Client;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Extensions.Aws.S3Driver;
using Temporalio.Extensions.Aws.S3Driver.AwsSdk;

using QaaS.Framework.Protocols.ConfigurationObjects.Temporal;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.Protocols.Protocols;

public sealed class TemporalProtocol : ITransactor, IConnectable, IDisposable
{
    private readonly TemporalTransactorConfig _configuration;
    private readonly ILogger _logger;
    private readonly TimeSpan _waitTimeout;
    private ITemporalClient? _client;
    private IAmazonS3? _s3Client;

    public TemporalProtocol(
        TemporalTransactorConfig configuration,
        ILogger logger,
        TimeSpan waitTimeout
    )
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _waitTimeout = waitTimeout;
    }

    public SerializationType? GetInputCommunicationSerializationType() => null;

    public SerializationType? GetOutputCommunicationSerializationType() => null;

    public void Connect() => ConnectAsyncCore(CancellationToken.None).GetAwaiter().GetResult();

    private async Task ConnectAsyncCore(CancellationToken cancellationToken)
    {
        if (_client is not null)
            return;

        var s3Config = new AmazonS3Config
        {
            ForcePathStyle = _configuration.S3!.ForcePathStyle,
        };
        if (!string.IsNullOrWhiteSpace(_configuration.S3.Region))
            s3Config.RegionEndpoint = RegionEndpoint.GetBySystemName(_configuration.S3.Region);
        if (!string.IsNullOrWhiteSpace(_configuration.S3.ServiceUrl))
            s3Config.ServiceURL = _configuration.S3.ServiceUrl;

        _s3Client = new AmazonS3Client(s3Config);
        var driver = new S3StorageDriver(
            new AwsSdkS3StorageDriverClient(_s3Client),
            _configuration.S3.Bucket!
        );
        var connectOptions = new TemporalClientConnectOptions(_configuration.Endpoint!)
        {
            Namespace = _configuration.Namespace!,
            DataConverter = DataConverter.Default with
            {
                ExternalStorage = new ExternalStorage(driver),
            },
        };

        ConfigureAuthentication(connectOptions);
        _logger.LogDebug(
            "Connecting to Temporal endpoint {Endpoint} in namespace {Namespace} with external S3 bucket {Bucket}.",
            _configuration.Endpoint,
            _configuration.Namespace,
            _configuration.S3.Bucket
        );

        try
        {
            _client = await TemporalClient.ConnectAsync(connectOptions).WaitAsync(cancellationToken);
        }
        catch
        {
            _s3Client.Dispose();
            _s3Client = null;
            throw;
        }
    }

    public void Disconnect()
    {
        _client = null;
        _s3Client?.Dispose();
        _s3Client = null;
    }

    public Tuple<DetailedData<object>, DetailedData<object>?> Transact(Data<object> dataToSend) =>
        TransactAsyncCore(dataToSend, CancellationToken.None).GetAwaiter().GetResult();

    private async Task<Tuple<DetailedData<object>, DetailedData<object>?>> TransactAsyncCore(
        Data<object> dataToSend,
        CancellationToken cancellationToken = default
    )
    {
        var client = _client ?? throw new InvalidOperationException(
            "Temporal protocol must be connected before transacting."
        );
        var activityId = $"qaas-{Guid.NewGuid():N}";
        var startedAt = DateTime.UtcNow;
        using var waitCancellation = CreateWaitCancellation(cancellationToken);

        ActivityHandle handle;
        try
        {
            handle = await client.StartActivityAsync(
                _configuration.ActivityName!,
                [dataToSend.Body],
                BuildActivityOptions(activityId, waitCancellation.Token)
            );
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested && waitCancellation.IsCancellationRequested
        )
        {
            throw new TemporalActivityWaitTimeoutException(activityId, null, _waitTimeout);
        }

        var temporalMetadata = new Temporal
        {
            ActivityId = activityId,
            RunId = handle.RunId,
        };
        var inputMetadata = (dataToSend.MetaData ?? new MetaData()) with
        {
            Temporal = temporalMetadata,
        };
        var input = new DetailedData<object>
        {
            Body = dataToSend.Body,
            MetaData = inputMetadata,
            Timestamp = startedAt,
        };

        try
        {
            var result = await handle.GetResultAsync<object?>(new RpcOptions
            {
                CancellationToken = waitCancellation.Token,
            });
            var output = new DetailedData<object>
            {
                Body = result,
                MetaData = inputMetadata,
                Timestamp = DateTime.UtcNow,
            };
            return new Tuple<DetailedData<object>, DetailedData<object>?>(input, output);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested && waitCancellation.IsCancellationRequested
        )
        {
            throw new TemporalActivityWaitTimeoutException(activityId, handle.RunId, _waitTimeout);
        }
        catch (ActivityFailedException activityFailure)
        {
            throw new TemporalActivityFailedException(
                activityId,
                handle.RunId,
                activityFailure
            );
        }
    }

    public void Dispose() => Disconnect();

    private CancellationTokenSource CreateWaitCancellation(CancellationToken callerCancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        if (_waitTimeout > TimeSpan.Zero && _waitTimeout != Timeout.InfiniteTimeSpan)
            source.CancelAfter(_waitTimeout);
        return source;
    }

    private StartActivityOptions BuildActivityOptions(string activityId, CancellationToken cancellationToken)
    {
        var options = new StartActivityOptions(activityId, _configuration.TaskQueue!)
        {
            ScheduleToCloseTimeout = TimeSpan.FromMilliseconds(_configuration.ScheduleToCloseTimeoutMs),
            ScheduleToStartTimeout = _configuration.ScheduleToStartTimeoutMs is { } scheduleToStart
                ? TimeSpan.FromMilliseconds(scheduleToStart)
                : null,
            StartToCloseTimeout = _configuration.StartToCloseTimeoutMs is { } startToClose
                ? TimeSpan.FromMilliseconds(startToClose)
                : null,
            Rpc = new RpcOptions { CancellationToken = cancellationToken },
        };
        return options;
    }

    private void ConfigureAuthentication(TemporalClientConnectOptions options)
    {
        var authentication = _configuration.Authentication;
        if (authentication is null)
            return;

        if (!string.IsNullOrWhiteSpace(authentication.ApiKey))
        {
            options.ApiKey = authentication.ApiKey;
            return;
        }

        if (!string.IsNullOrWhiteSpace(authentication.ClientCertificatePath))
        {
            options.Tls = new TlsOptions
            {
                ClientCert = File.ReadAllBytes(authentication.ClientCertificatePath),
                ClientPrivateKey = File.ReadAllBytes(authentication.ClientPrivateKeyPath!),
            };
        }
    }
}

public sealed class TemporalActivityFailedException : Exception
{
    public TemporalActivityFailedException(
        string activityId,
        string? runId,
        Exception innerException
    )
        : base($"Temporal Activity '{activityId}' failed.", innerException)
    {
        ActivityId = activityId;
        RunId = runId;
    }

    public string ActivityId { get; }

    public string? RunId { get; }
}

public sealed class TemporalActivityWaitTimeoutException : TimeoutException
{
    public TemporalActivityWaitTimeoutException(string activityId, string? runId, TimeSpan timeout)
        : base($"QaaS stopped waiting for Temporal Activity '{activityId}' after {timeout}.")
    {
        ActivityId = activityId;
        RunId = runId;
    }

    public string ActivityId { get; }

    public string? RunId { get; }
}
