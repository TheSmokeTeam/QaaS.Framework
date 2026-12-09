using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json;
using Amazon.S3;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Temporal;
using QaaS.Framework.Protocols.Utils.S3Utils;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using QaaS.Framework.Serialization;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Extensions.Aws.S3Driver;
using Temporalio.Extensions.Aws.S3Driver.AwsSdk;

namespace QaaS.Framework.Protocols.Protocols;

/// <summary>Starts a standalone Temporal activity with one argument and waits on its accepted execution.</summary>
/// <remarks>One Runner transaction action shares this client across its invocations. Each start receives a new
/// activity ID. A local wait expiry leaves accepted remote work under Temporal's schedule-to-close timeout.</remarks>
public sealed class TemporalProtocol : ITransactor, IDisposable
{
    private readonly ITemporalClient _client;
    private readonly AmazonS3Client? _storage;
    private readonly ILogger _logger;
    private readonly string _activity;
    private readonly string _queue;
    private readonly TimeSpan _remoteTimeout;
    private readonly TimeSpan _timeout;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lifetime = new();
    private bool _disposed;

    // The action and each unfinished SDK operation hold one reference to the shared storage client.
    private int _owners = 1;

    /// <summary>Validates the action settings and creates its shared Temporal client and optional S3 client.</summary>
    /// <param name="config">Service, activity, and external storage settings for this action.</param>
    /// <param name="logger">Receives execution IDs and lifecycle events.</param>
    /// <param name="timeout">Local budget applied separately to start acknowledgement and result polling.</param>
    /// <param name="createClient">Optional internal factory for constructing a client from the configured options.
    /// The default SDK factory defers connecting until the first activity call.</param>
    internal TemporalProtocol(
        TemporalTransactorConfig config,
        ILogger logger,
        TimeSpan timeout,
        Func<TemporalClientConnectOptions, ITemporalClient>? createClient = null
    )
    {
        Validator.ValidateObject(config, new(config), validateAllProperties: true);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                "Temporal TimeoutMs must be positive and fit an Int32."
            );
        _logger = logger;
        _activity = config.ActivityName!;
        _queue = config.TaskQueue!;
        _remoteTimeout = TimeSpan.FromMilliseconds(config.ScheduleToCloseTimeoutMs!.Value);
        _timeout = timeout;
        var converter = DataConverter.Default;
        try
        {
            if (config.S3 is { } s3)
            {
                Validator.ValidateObject(s3, new(s3), validateAllProperties: true);
                _storage = S3ClientFactory.Create(s3, s3.Region);
                converter = converter with
                {
                    ExternalStorage = new ExternalStorage(
                        new S3StorageDriver(
                            new AwsSdkS3StorageDriverClient(_storage),
                            s3.StorageBucket!
                        )
                    ),
                };
            }
            createClient ??= TemporalClient.CreateLazy;
            _client = createClient(
                new(config.TargetHost!) { Namespace = config.Namespace!, DataConverter = converter }
            );
            _logger.LogDebug(
                "Configured Temporal activity {ActivityName} in namespace {Namespace} on queue {TaskQueue} with local wait {LocalTimeout}, schedule-to-close timeout {ScheduleToCloseTimeout} and external storage enabled={ExternalStorageEnabled}",
                _activity,
                config.Namespace,
                _queue,
                _timeout,
                _remoteTimeout,
                _storage != null
            );
        }
        catch
        {
            _shutdown.Dispose();
            _storage?.Dispose();
            throw;
        }
    }

    /// <summary>Uses typed JSON to preserve the original input when Runner persists session data.</summary>
    public SerializationType? GetInputCommunicationSerializationType() => SerializationType.Json;

    /// <summary>Uses typed JSON to preserve the decoded result in reports and saved sessions.</summary>
    public SerializationType? GetOutputCommunicationSerializationType() => SerializationType.Json;

    /// <summary>Passes the input body as one activity argument, including array or null bodies.</summary>
    /// <param name="dataToSend">Original request body and metadata selected by Runner.</param>
    /// <returns>The timestamped request and decoded response with their shared Temporal execution identity.</returns>
    /// <exception cref="TimeoutException">The local acknowledgement or result wait expired or was interrupted.</exception>
    /// <exception cref="InvalidOperationException">Temporal rejected the request, the activity failed, or its payload could not be read.</exception>
    /// <exception cref="ObjectDisposedException">The action has disposed its transactor.</exception>
    /// <qaas-docs group="Framework APIs" subgroup="Protocols" />
    public Tuple<DetailedData<object>, DetailedData<object>?> Transact(Data<object> dataToSend) =>
        TransactAsync(dataToSend).GetAwaiter().GetResult();

    /// <summary>Starts one activity with a unique ID, waits on its accepted handle, and correlates the result to the input.</summary>
    /// <remarks>A local timeout or shutdown interrupts the wait. An unacknowledged start is never replayed,
    /// and an accepted execution continues under its remote timeout.</remarks>
    private async Task<Tuple<DetailedData<object>, DetailedData<object>?>> TransactAsync(
        Data<object> input
    )
    {
        var id = Guid.NewGuid().ToString();
        var started = DateTime.UtcNow;
        var startTimestamp = Stopwatch.GetTimestamp();
        string? runId = null;
        var stage = "start";
        CancellationTokenSource cancel;
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancel = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            Interlocked.Increment(ref _owners);
        }
        Task? pending = null;
        try
        {
            cancel.CancelAfter(_timeout);
            _logger.LogInformation(
                "Starting Temporal activity {ActivityName} with ID {ActivityId} on queue {TaskQueue}",
                _activity,
                id,
                _queue
            );
            var start = _client.StartActivityAsync(
                _activity,
                [input.Body],
                new(id, _queue)
                {
                    ScheduleToCloseTimeout = _remoteTimeout,
                    IdReusePolicy = ActivityIdReusePolicy.RejectDuplicate,
                    Rpc = new() { CancellationToken = cancel.Token, Retry = false },
                }
            );
            pending = start;
            var handle = await start.WaitAsync(cancel.Token).ConfigureAwait(false);
            runId = handle.RunId;
            stage = "result";
            _logger.LogInformation(
                "Accepted Temporal activity {ActivityId}, run {RunId}, waiting for result",
                id,
                runId
            );
            // The local result budget starts at acceptance. Cancelling a poll leaves the remote execution running.
            cancel.CancelAfter(_timeout);
            var read = handle.GetResultAsync<IRawValue?>(
                new() { CancellationToken = cancel.Token }
            );
            pending = read;
            var raw = await read.WaitAsync(cancel.Token).ConfigureAwait(false);
            stage = "decode";
            var result = Decode(raw);
            _logger.LogInformation(
                "Completed Temporal activity {ActivityId}, run {RunId}, after {ElapsedMs} ms",
                id,
                runId,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds
            );
            var identity = new Temporal(id, runId);
            var request = input.CloneDetailed(started) with
            {
                MetaData = (input.MetaData ?? new()) with { Temporal = identity },
            };
            return new(
                request,
                new()
                {
                    Body = result,
                    Timestamp = DateTime.UtcNow,
                    MetaData = new() { Temporal = identity },
                }
            );
        }
        catch (Exception e)
            when (cancel.IsCancellationRequested
                && (e is OperationCanceledException || e is RpcException)
            )
        {
            var phase = stage == "start" ? "start acknowledgement" : stage;
            var reason = _shutdown.IsCancellationRequested
                ? "local shutdown interrupted"
                : "local wait expired for";
            throw new TimeoutException(
                ReportFailure(
                    LogLevel.Warning,
                    $"{reason} {phase}",
                    id,
                    runId,
                    " Remote outcome unknown."
                )
            );
        }
        catch (Exception e)
        {
            var outcome =
                stage == "start"
                && e
                    is RpcException
                    {
                        Code: RpcException.StatusCode.Unavailable
                            or RpcException.StatusCode.DeadlineExceeded
                            or RpcException.StatusCode.Unknown
                    }
                    ? " Start acknowledgement uncertain; remote outcome unknown."
                    : "";
            throw new InvalidOperationException(
                ReportFailure(
                    LogLevel.Error,
                    $"{stage} failed ({FailureCause(e)})",
                    id,
                    runId,
                    outcome
                )
            );
        }
        finally
        {
            // External storage I/O may outlive RPC cancellation. Keep its client alive until that operation finishes.
            if (pending is { IsCompleted: false })
                _ = pending.ContinueWith(
                    t =>
                    {
                        _ = t.Exception;
                        Release(cancel);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            else
                Release(cancel);
        }
    }

    /// <summary>Logs the classified failure and returns its diagnostic without exposing the remote exception or payload.</summary>
    private string ReportFailure(
        LogLevel level,
        string reason,
        string activityId,
        string? runId,
        string outcome
    )
    {
        var reportedRunId = runId ?? "unknown";
        _logger.Log(
            level,
            "Temporal {FailureReason} for activity {ActivityId} (run {RunId}).{RemoteOutcome}",
            reason,
            activityId,
            reportedRunId,
            outcome
        );
        return $"Temporal {reason}. ActivityId={activityId}, RunId={reportedRunId}.{outcome}";
    }

    /// <summary>Converts a retrieved Temporal result into the body exposed to QaaS assertions.</summary>
    /// <returns>A byte array for binary data, a string for JSON text, null for null or void results,
    /// or a <see cref="JsonElement"/> for other JSON values.</returns>
    internal static object? Decode(IRawValue? raw)
    {
        if (raw == null)
            return null;
        var binary =
            raw.Payload.Metadata.TryGetValue("encoding", out var encoding)
            && encoding.ToStringUtf8() == "binary/plain";
        var result = DataConverter.Default.PayloadConverter.ToValue(
            raw.Payload,
            binary ? typeof(byte[]) : typeof(object)
        );
        return result is JsonElement { ValueKind: JsonValueKind.String } text
            ? text.GetString()
            : result;
    }

    /// <summary>Classifies nested activity, timeout, S3 and RPC failures for diagnostics.</summary>
    /// <remarks>Uses exception types and status codes because remote messages can contain payloads or credentials.</remarks>
    private static string FailureCause(Exception error)
    {
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            if (e is TimeoutFailureException remote)
                return $"remote activity timeout: {remote.TimeoutType}";
            if (e is AmazonS3Exception s3)
                return $"S3 storage: HTTP {(int)s3.StatusCode}";
            if (e is RpcException rpc)
                return $"service RPC: {rpc.Code}";
            if (e is ApplicationFailureException)
                return "remote activity application failure";
        }

        return error is ActivityFailedException
            ? "remote activity failure"
            : $"payload conversion or transport: {error.GetType().Name}";
    }

    /// <summary>Disposes one invocation's local cancellation source and releases its storage reference after SDK I/O finishes.</summary>
    private void Release(CancellationTokenSource cancel)
    {
        cancel.Dispose();
        ReleaseStorage();
    }

    /// <summary>Drops one ownership reference. The last action or SDK operation to release it disposes the shared S3 client.</summary>
    private void ReleaseStorage()
    {
        if (Interlocked.Decrement(ref _owners) == 0)
            _storage?.Dispose();
    }

    /// <summary>Interrupts local waits. Accepted remote activities continue under their Temporal timeouts.</summary>
    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        try
        {
            _shutdown.Cancel();
        }
        finally
        {
            _shutdown.Dispose();
            ReleaseStorage();
        }
    }
}
