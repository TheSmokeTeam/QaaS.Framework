using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.RabbitMq;
using QaaS.Framework.SDK.Extensions;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using QaaS.Framework.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace QaaS.Framework.Protocols.Protocols;

public partial class RabbitMqProtocol : IReader, ISender, IChunkSender, IDisposable
{
    private const string DefaultName = "QaaS";
    private readonly ILogger _logger;
    private readonly object _sendLock = new();
    private readonly bool _validateEveryOperation;
    private readonly bool _publisherConfirms;
    private Channel<Delivery>? _deliveries;
    private volatile RabbitMq? _normalizedDefaults;
    private readonly int _publisherChannelCount = 1;
    private PublisherChannels? _publishers;

    private readonly record struct Delivery(ulong Tag, RabbitMq Metadata, byte[] Body);
    private CancellationTokenSource? _subscriptionCancellation;
    private string? _consumerTag;
    private int _disposed;
    private readonly ushort _acknowledgementBatchSize = 1;
    private int _pendingAcknowledgements;
    private ulong _lastReadTag;
    private IConnection _connection = null!;
    private IChannel _channel = null!;

    private readonly string? _queueName;
    private readonly RabbitMq? _defaultMetaData;
    private string ExchangeName { get; set; } = string.Empty;
    private string RoutingKey { get; set; } = string.Empty;

    private readonly RabbitMqReaderConfig? _rabbitMqReaderConfig;
    private readonly string _defaultQueueName = $"{DefaultName}_{Guid.NewGuid()}";

    private IConnectionFactory ConnectionFactory { get; set; }

    public RabbitMqProtocol(RabbitMqReaderConfig configurations, ILogger logger)
        : this((BaseRabbitMqConfig)configurations, logger)
    {
        RoutingKey = configurations.RoutingKey;
        ExchangeName = configurations.ExchangeName ?? string.Empty;
        _queueName = configurations.QueueName;
        _rabbitMqReaderConfig = configurations;
        _acknowledgementBatchSize = configurations.AcknowledgementBatchSize;
        ArgumentOutOfRangeException.ThrowIfZero(_acknowledgementBatchSize, nameof(configurations.AcknowledgementBatchSize));
        if (_acknowledgementBatchSize > 1 && !configurations.UseSubscription)
            throw new ArgumentException("Batched acknowledgements require UseSubscription.");
        if (_acknowledgementBatchSize > 1 && _acknowledgementBatchSize > configurations.PrefetchCount)
            throw new ArgumentException("AcknowledgementBatchSize cannot exceed PrefetchCount.");
    }

    public RabbitMqProtocol(RabbitMqSenderConfig configurations, ILogger logger)
        : this((BaseRabbitMqConfig)configurations, logger)
    {
        // When sending directly to a queue the exchange value is an empty string (rabbitmq's default exchange which is
        // implicitly connected to every queue), and the routing key represents the queue's name.
        RoutingKey = configurations.QueueName ?? configurations.RoutingKey;
        ExchangeName =
            configurations.QueueName != null ? string.Empty : configurations.ExchangeName!;

        ArgumentOutOfRangeException.ThrowIfLessThan(configurations.PublisherChannelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(configurations.PublisherChannelCount, (int)ushort.MaxValue);
        _publisherChannelCount = configurations.PublisherChannelCount;
        _publisherConfirms = configurations.PublisherConfirms;
        _defaultMetaData = new RabbitMq
        {
            RoutingKey = RoutingKey,
            AppId = configurations.AppId,
            ClusterId = configurations.ClusterId,
            ContentEncoding = configurations.ContentEncoding,
            ContentType = configurations.ContentType,
            CorrelationId = configurations.CorrelationId,
            DeliveryMode = configurations.DeliveryMode,
            Expiration = configurations.Expiration,
            Headers = configurations.Headers,
            MessageId = configurations.MessageId,
            Persistent = configurations.Persistent,
            Priority = configurations.Priority,
            ReplyTo = configurations.ReplyTo,
            TimestampUnixTime = configurations.TimestampUnixTime,
            Type = configurations.Type,
            UserId = configurations.UserId,
        };
    }

    internal RabbitMqProtocol(
        RabbitMqReaderConfig configurations,
        ILogger logger,
        IConnectionFactory factory
    )
        : this(configurations, logger) => ConnectionFactory = factory;

    internal RabbitMqProtocol(
        RabbitMqSenderConfig configurations,
        ILogger logger,
        IConnectionFactory factory
    )
        : this(configurations, logger) => ConnectionFactory = factory;

    public RabbitMqProtocol(BaseRabbitMqConfig configurations, ILogger logger)
    {
        _logger = logger;
        _validateEveryOperation = configurations.ValidateTopologyOnEveryOperation;
        ConnectionFactory = new ConnectionFactory
        {
            HostName = configurations.Host!,
            Port = configurations.Port,
            UserName = configurations.Username,
            Password = configurations.Password,
            VirtualHost = configurations.VirtualHost,
            ContinuationTimeout = TimeSpan.FromSeconds(configurations.ContinuationTimeoutSeconds),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(
                configurations.RequestedConnectionTimeoutSeconds
            ),
            HandshakeContinuationTimeout = TimeSpan.FromSeconds(
                configurations.HandshakeContinuationTimeoutSeconds
            ),
        };
    }

    public SerializationType? GetSerializationType() => null;

    public DetailedData<object>? Read(TimeSpan timeout)
    {
        if (_deliveries != null)
        {
            if (_acknowledgementBatchSize == 1)
                return ReadDelivery(_deliveries.Reader, timeout);

            // A multiple acknowledgement covers every preceding delivery on this
            // channel. Keep the order even for callers issuing concurrent reads.
            lock (_sendLock)
            {
                if (_pendingAcknowledgements < 0 || _subscriptionCancellation!.IsCancellationRequested)
                    throw new InvalidOperationException("Reconnect before reading from this RabbitMQ subscription.");
                return ReadDelivery(_deliveries.Reader, timeout);
            }
        }

        if (_validateEveryOperation)
            _channel.QueueDeclarePassiveAsync(_queueName ?? _defaultQueueName).GetAwaiter().GetResult();

        using var cancellation = new CancellationTokenSource(timeout);
        while (!cancellation.IsCancellationRequested)
        {
            var message = _channel
                .BasicGetAsync(_queueName ?? _defaultQueueName, true)
                .GetAwaiter()
                .GetResult();
            if (message != null)
                return Received(message.Body.ToArray(), CaptureMetadata(message.RoutingKey, message.BasicProperties));
        }
        return null;
    }

    private DetailedData<object>? ReadDelivery(ChannelReader<Delivery> reader, TimeSpan timeout)
    {
        // Buffered deliveries normally need neither a timer nor a task. Use the original
        // cancellation path for zero and out-of-range timeouts before removing a message.
        if (timeout.TotalMilliseconds is < 1 or >= uint.MaxValue || !reader.TryRead(out var delivery))
        {
            using var cancellation = new CancellationTokenSource(timeout);
            FlushAcknowledgements();
            if (cancellation.IsCancellationRequested)
                return null;
            try
            {
                delivery = reader.ReadAsync(cancellation.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return null;
            }
        }

        if (_acknowledgementBatchSize == 1)
            Acknowledge(delivery.Tag, false);
        else
        {
            _lastReadTag = delivery.Tag;
            if (++_pendingAcknowledgements == _acknowledgementBatchSize)
                FlushAcknowledgements();
        }
        return Received(delivery.Body, delivery.Metadata);
    }

    private void FlushAcknowledgements()
    {
        if (_pendingAcknowledgements <= 0)
            return;

        var multiple = _pendingAcknowledgements > 1;
        // A failed write may already have reached the broker. Neither a retry nor a
        // subsequent multiple acknowledgement is safe until a new subscription.
        _pendingAcknowledgements = -1;
        Acknowledge(_lastReadTag, multiple);
        _pendingAcknowledgements = 0;
    }

    // Read is synchronous. A pooled ValueTask cannot be consumed until the write completes.
    // The receipt timeout applies to waiting for a delivery, never to its acknowledgement.
    private void Acknowledge(ulong tag, bool multiple) =>
        _channel.BasicAckAsync(tag, multiple).AsTask().GetAwaiter().GetResult();

    private void EndSubscription()
    {
        _subscriptionCancellation?.Cancel();
        _deliveries?.Writer.TryComplete();
        if (_acknowledgementBatchSize > 1)
        {
            lock (_sendLock)
                FlushAcknowledgements();
        }
    }

    private DetailedData<object> Received(byte[] body, RabbitMq metadata)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Read message in bytes from Queue {QueueName}", _queueName);
        return new DetailedData<object>
        {
            Body = body,
            MetaData = new MetaData { RabbitMq = metadata },
            Timestamp = DateTime.UtcNow,
        };
    }

    private static RabbitMq CaptureMetadata(string routingKey, IReadOnlyBasicProperties properties) =>
        new()
        {
            RoutingKey = routingKey,
            AppId = properties.IsAppIdPresent()
                ? properties.AppId
                : null,
            ClusterId = properties.IsClusterIdPresent()
                ? properties.ClusterId
                : null,
            ContentEncoding = properties.IsContentEncodingPresent()
                ? properties.ContentEncoding
                : null,
            ContentType = properties.IsContentTypePresent()
                ? properties.ContentType
                : null,
            CorrelationId = properties.IsCorrelationIdPresent()
                ? properties.CorrelationId
                : null,
            DeliveryMode = properties.IsDeliveryModePresent()
                ? (int)properties.DeliveryMode
                : null,
            Expiration = properties.IsExpirationPresent()
                ? properties.Expiration
                : null,
            Headers = properties.IsHeadersPresent()
                ? properties.Headers
                : null,
            MessageId = properties.IsMessageIdPresent()
                ? properties.MessageId
                : null,
            Persistent = properties.IsDeliveryModePresent()
                ? properties.Persistent
                : null,
            Priority = properties.IsPriorityPresent()
                ? properties.Priority
                : null,
            ReplyTo = properties.IsReplyToPresent()
                ? properties.ReplyTo
                : null,
            TimestampUnixTime = properties.IsTimestampPresent()
                ? properties.Timestamp.UnixTime
                : null,
            Type = properties.IsTypePresent()
                ? properties.Type
                : null,
            UserId = properties.IsUserIdPresent()
                ? properties.UserId
                : null,
        };

    public DetailedData<object> Send(Data<object> dataToSend)
    {
        // All writes, including passive declarations and confirms, are exclusive to a channel.
        if (_publishers is { } publishers)
        {
            var channel = publishers.Rent();
            try
            {
                return SendOnChannel(channel, dataToSend, isolateHeaders: true);
            }
            finally
            {
                publishers.Return(channel);
            }
        }

        lock (_sendLock)
            return SendOnChannel(_channel, dataToSend, isolateHeaders: false);
    }

    private DetailedData<object> SendOnChannel(IChannel channel, Data<object> dataToSend, bool isolateHeaders)
    {
        // ISender is synchronous. An incomplete ValueTask can be backed by IValueTaskSource.
        // Convert it to a Task before waiting for the write or its confirmation.
        Publish(channel, dataToSend, isolateHeaders).AsTask().GetAwaiter().GetResult();
        return Sent(dataToSend);
    }

    private ValueTask Publish(IChannel channel, Data<object> dataToSend, bool isolateHeaders)
    {
        var metadata = NormalizeRabbitMqMetadata(dataToSend.MetaData?.RabbitMq);
        var routingKey = metadata.RoutingKey ?? RoutingKey;
        var body = dataToSend.GetByteBody();

        if (_validateEveryOperation && !string.IsNullOrEmpty(ExchangeName))
        {
            channel.ExchangeDeclarePassiveAsync(ExchangeName).GetAwaiter().GetResult(); // Before sending check if exchange exists
        }

        var basicProperties = CreateBasicProperties(metadata);
        if (isolateHeaders && basicProperties?.Headers is { } headers)
        {
            // The client may inject confirmation or tracing headers. Overlapping writes
            // need a private copy. Keep the existing dictionary on ordinary single sends.
            var comparer = (headers as Dictionary<string, object?>)?.Comparer ?? StringComparer.Ordinal;
            basicProperties.Headers = new Dictionary<string, object?>(headers, comparer);
        }

        return basicProperties == null
            ? channel.BasicPublishAsync(ExchangeName, routingKey, true, body)
            : channel.BasicPublishAsync(ExchangeName, routingKey, true, basicProperties, body);
    }

    private DetailedData<object> Sent(Data<object> dataToSend)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug(
                "Sent message in bytes to Exchange {ExchangeName}, Queue {QueueName}",
                ExchangeName,
                _queueName
            );
        return dataToSend.CloneDetailed();
    }

    private static IDictionary<string, object?>? NormalizeHeaders(
        IDictionary<string, object?>? headers
    ) => headers is { Count: > 0 } ? headers : null;

    private static string? NormalizeOptionalString(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private RabbitMq NormalizeRabbitMqMetadata(RabbitMq? metadata)
    {
        var defaultMetadata =
            _defaultMetaData
            ?? throw new InvalidOperationException(
                "RabbitMQ sender metadata defaults were not initialized."
            );
        // Defaults without a header dictionary are immutable. Resolve them on the first
        // send so invalid configuration still fails at send time, not during construction.
        var cacheable = metadata == null && defaultMetadata.Headers == null;
        if (cacheable && _normalizedDefaults is { } defaults)
            return defaults;

        var resolvedDeliveryMode = metadata?.DeliveryMode ?? defaultMetadata.DeliveryMode;
        var resolvedPriority = metadata?.Priority ?? defaultMetadata.Priority;
        var resolvedTimestamp = metadata?.TimestampUnixTime ?? defaultMetadata.TimestampUnixTime;

        var normalized = new RabbitMq
        {
            RoutingKey = NormalizeOptionalString(metadata?.RoutingKey) ?? RoutingKey,
            AppId = NormalizeOptionalString(metadata?.AppId ?? defaultMetadata.AppId),
            ClusterId = NormalizeOptionalString(metadata?.ClusterId ?? defaultMetadata.ClusterId),
            ContentEncoding = NormalizeOptionalString(
                metadata?.ContentEncoding ?? defaultMetadata.ContentEncoding
            ),
            ContentType = NormalizeOptionalString(
                metadata?.ContentType ?? defaultMetadata.ContentType
            ),
            CorrelationId = NormalizeOptionalString(
                metadata?.CorrelationId ?? defaultMetadata.CorrelationId
            ),
            DeliveryMode = NormalizeDeliveryMode(resolvedDeliveryMode),
            Expiration = NormalizeOptionalString(
                metadata?.Expiration ?? defaultMetadata.Expiration
            ),
            Headers = NormalizeHeaders(metadata?.Headers ?? defaultMetadata.Headers),
            MessageId = NormalizeOptionalString(metadata?.MessageId ?? defaultMetadata.MessageId),
            Persistent = metadata?.Persistent ?? defaultMetadata.Persistent,
            Priority = NormalizePriority(resolvedPriority),
            ReplyTo = NormalizeOptionalString(metadata?.ReplyTo ?? defaultMetadata.ReplyTo),
            TimestampUnixTime = NormalizeTimestamp(resolvedTimestamp),
            Type = NormalizeOptionalString(metadata?.Type ?? defaultMetadata.Type),
            UserId = NormalizeOptionalString(metadata?.UserId ?? defaultMetadata.UserId),
        };
        if (cacheable)
            _normalizedDefaults = normalized;
        return normalized;
    }

    private static BasicProperties? CreateBasicProperties(RabbitMq metadata)
    {
        // Allocate properties only when the client needs them. No setter delegates
        // or mutable BasicProperties are shared between publishes.
        BasicProperties? properties = null;
        if (metadata.AppId != null)
            (properties ??= new BasicProperties()).AppId = metadata.AppId;
        if (metadata.ClusterId != null)
            (properties ??= new BasicProperties()).ClusterId = metadata.ClusterId;
        if (metadata.ContentEncoding != null)
            (properties ??= new BasicProperties()).ContentEncoding = metadata.ContentEncoding;
        if (metadata.ContentType != null)
            (properties ??= new BasicProperties()).ContentType = metadata.ContentType;
        if (metadata.CorrelationId != null)
            (properties ??= new BasicProperties()).CorrelationId = metadata.CorrelationId;
        if (metadata.Expiration != null)
            (properties ??= new BasicProperties()).Expiration = metadata.Expiration;
        if (metadata.MessageId != null)
            (properties ??= new BasicProperties()).MessageId = metadata.MessageId;
        if (metadata.ReplyTo != null)
            (properties ??= new BasicProperties()).ReplyTo = metadata.ReplyTo;
        if (metadata.Type != null)
            (properties ??= new BasicProperties()).Type = metadata.Type;
        if (metadata.UserId != null)
            (properties ??= new BasicProperties()).UserId = metadata.UserId;
        if (metadata.Headers != null)
            (properties ??= new BasicProperties()).Headers = metadata.Headers;
        if (metadata.DeliveryMode.HasValue)
            (properties ??= new BasicProperties()).DeliveryMode = (DeliveryModes)metadata.DeliveryMode.Value;
        else if (metadata.Persistent.HasValue)
            (properties ??= new BasicProperties()).Persistent = metadata.Persistent.Value;
        if (metadata.Priority.HasValue)
            (properties ??= new BasicProperties()).Priority = (byte)metadata.Priority.Value;
        if (metadata.TimestampUnixTime.HasValue)
            (properties ??= new BasicProperties()).Timestamp = new AmqpTimestamp(metadata.TimestampUnixTime.Value);

        return properties;
    }

    private static int? NormalizeDeliveryMode(int? value)
    {
        if (value is null)
            return null;
        if (value is < 1 or > 2)
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "RabbitMQ delivery mode must be 1 (transient) or 2 (persistent)."
            );

        return value;
    }

    private static int? NormalizePriority(int? value)
    {
        if (value is null)
            return null;
        if (value is < 0 or > byte.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "RabbitMQ priority must be between 0 and 255."
            );

        return value;
    }

    private static long? NormalizeTimestamp(long? value)
    {
        if (value is null)
            return null;
        if (value < 0)
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "RabbitMQ timestamp must be a non-negative Unix time value."
            );

        return value;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            Finish(disposing: true);
        }
        finally
        {
            _subscriptionCancellation?.Dispose();
        }
    }

    // ISender and IReader expose synchronous connection lifecycles.
    private IChannel OpenChannel() => _connection
        .CreateChannelAsync(_publisherConfirms ? new CreateChannelOptions(true, true) : null)
        .GetAwaiter()
        .GetResult();

    public void Connect()
    {
        _connection = ConnectionFactory.CreateConnectionAsync().GetAwaiter().GetResult();
        Volatile.Write(ref _disposed, 0);
        _channel = OpenChannel();
        if (_rabbitMqReaderConfig == null)
        {
            if (!_validateEveryOperation && !string.IsNullOrEmpty(ExchangeName))
                _channel.ExchangeDeclarePassiveAsync(ExchangeName).GetAwaiter().GetResult();
            if (_publisherChannelCount > 1)
            {
                var negotiated = _connection.ChannelMax;
                var limit = negotiated == 0 ? _publisherChannelCount : Math.Min(negotiated, _publisherChannelCount);
                _publishers = new PublisherChannels(_channel, limit, OpenChannel);
            }
            return;
        }

        var queueToDeclare = _queueName ?? _defaultQueueName;
        var arguments = BuildReaderQueueArguments();

        _channel
            .QueueDeclareAsync(
                queue: queueToDeclare,
                durable: _rabbitMqReaderConfig.Durable,
                exclusive: _rabbitMqReaderConfig.Exclusive,
                autoDelete: _rabbitMqReaderConfig.AutoDelete,
                arguments: arguments.Count > 0 ? arguments : null
            )
            .GetAwaiter()
            .GetResult();

        if (!string.IsNullOrEmpty(ExchangeName))
        {
            _channel
                .QueueBindAsync(queueToDeclare, ExchangeName, RoutingKey)
                .GetAwaiter()
                .GetResult();
        }
        if (_rabbitMqReaderConfig.UseSubscription)
            StartSubscription(queueToDeclare);
    }

    private void StartSubscription(string queue)
    {
        var capacity = _rabbitMqReaderConfig!.PrefetchCount;
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, _acknowledgementBatchSize);
        _pendingAcknowledgements = 0;
        _subscriptionCancellation?.Dispose();
        var cancellation = _subscriptionCancellation = new CancellationTokenSource();
        var deliveries = _deliveries = Channel.CreateBounded<Delivery>(
            new BoundedChannelOptions(capacity)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );
        _channel.BasicQosAsync(0, capacity, false).GetAwaiter().GetResult();
        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            // The RabbitMQ receive memory is valid only during the callback.
            var copy = new Delivery(
                delivery.DeliveryTag,
                CaptureMetadata(delivery.RoutingKey, delivery.BasicProperties),
                delivery.Body.ToArray()
            );
            if (deliveries.Writer.TryWrite(copy))
                return;
            try
            {
                await deliveries.Writer.WriteAsync(copy, cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        };
        consumer.ShutdownAsync += (_, _) =>
        {
            deliveries.Writer.TryComplete(new IOException("RabbitMQ subscription channel closed."));
            return Task.CompletedTask;
        };
        consumer.UnregisteredAsync += (_, _) =>
        {
            if (!cancellation.IsCancellationRequested)
                deliveries.Writer.TryComplete(
                    new IOException("RabbitMQ subscription was cancelled by the broker.")
                );
            return Task.CompletedTask;
        };
        _consumerTag = _channel.BasicConsumeAsync(queue, false, consumer).GetAwaiter().GetResult();
    }

    private Dictionary<string, object?> BuildReaderQueueArguments()
    {
        var rawArguments =
            _rabbitMqReaderConfig?.Arguments != null
                ? new Dictionary<string, object?>(_rabbitMqReaderConfig.Arguments)
                : new Dictionary<string, object?>();

        var arguments = new Dictionary<string, object?>();
        foreach (var (key, value) in rawArguments)
        {
            if (value is string strVal)
            {
                if (int.TryParse(strVal, out var intVal))
                {
                    arguments[key] = intVal;
                }
                else if (long.TryParse(strVal, out var longVal))
                {
                    arguments[key] = longVal;
                }
                else if (bool.TryParse(strVal, out var boolVal))
                {
                    arguments[key] = boolVal;
                }
                else
                {
                    arguments[key] = strVal;
                }
            }
            else
            {
                arguments[key] = value;
            }
        }

        if (
            _queueName == null
            && !arguments.ContainsKey("x-expires")
            && _rabbitMqReaderConfig != null
        )
        {
            arguments["x-expires"] = (int)
                TimeSpan
                    .FromMilliseconds(_rabbitMqReaderConfig.CreatedQueueTimeToExpireMs)
                    .TotalMilliseconds;
        }

        return arguments;
    }

    public void Disconnect() => Finish(disposing: false);

    private void Finish(bool disposing)
    {
        var drained = false;
        try
        {
            EndSubscription();
            _publishers?.Dispose();
            drained = true;
            if (disposing)
                return;

            if (_consumerTag != null)
            {
                _channel.BasicCancelAsync(_consumerTag).GetAwaiter().GetResult();
                _consumerTag = null;
            }
            if (_rabbitMqReaderConfig != null && _queueName == null)
                _channel.QueueDeleteAsync(_defaultQueueName).GetAwaiter().GetResult();
        }
        finally
        {
            CloseTransport(disposing, drained);
        }
    }

    private void CloseTransport(bool disposing, bool drained)
    {
        // A failed acknowledgement or publisher drain determines delivery status.
        // Keep that error primary, and report any additional cleanup failures.
        try
        {
            if (disposing)
                _channel?.Dispose();
            else
                _channel.CloseAsync().GetAwaiter().GetResult();
        }
        catch (Exception cleanup) when (!drained)
        {
            _logger.LogWarning(cleanup, "Failed to close RabbitMQ channel after a delivery failure");
        }
        finally
        {
            try
            {
                if (disposing)
                    _connection?.Dispose();
                else
                    _connection.CloseAsync().GetAwaiter().GetResult();
            }
            catch (Exception cleanup) when (!drained)
            {
                _logger.LogWarning(cleanup, "Failed to close RabbitMQ connection after a delivery failure");
            }
        }
    }
}
