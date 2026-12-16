using System.Reflection;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Grpc;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.Protocols.Protocols;

public class GrpcProtocol : ITransactor, IDisposable, IAsyncDisposable
{
    private readonly ILogger _logger;
    private const string GrpcServiceClientSuffix = "Client";
    private readonly ClientBase _serviceClient;
    private readonly MethodInfo _rpcMethod;
    private readonly TimeSpan? _timeout;
    private readonly Lazy<Func<object, CallOptions, Task<IMessage>>> _asyncCall;
    private Channel? _channel;

    public GrpcProtocol(GrpcTransactorConfig configuration, ILogger logger, TimeSpan timeout)
    {
        _logger = logger;
        _timeout = timeout;

        var assembly = Assembly.Load(configuration.AssemblyName!);

        // Get service client
        var serviceType = assembly.GetType($"{configuration.ProtoNameSpace!}.{configuration.ServiceName!}",
            throwOnError: true)!;
        var serviceClientType = serviceType.GetNestedType($"{configuration.ServiceName!}{GrpcServiceClientSuffix}",
            BindingFlags.Public | BindingFlags.NonPublic)!;

        // Get service client method
        _rpcMethod = serviceClientType
                         .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                         .FirstOrDefault(m =>
                             m.Name == configuration.RpcName!
                             && m.GetParameters().Length == 2
                             && m.GetParameters()[1].ParameterType == typeof(CallOptions)) ??
                     throw new ArgumentException(
                         $"Could not find rpc method {configuration.RpcName!} in service client {serviceClientType}");

        _asyncCall = new Lazy<Func<object, CallOptions, Task<IMessage>>>(BindAsyncCall);
        _channel = new Channel($"{configuration.Host}:{configuration.Port}", ChannelCredentials.Insecure);
        try
        {
            _serviceClient = (ClientBase)Activator.CreateInstance(serviceClientType, _channel)!;
        }
        finally
        {
            if (_serviceClient == null)
                Dispose();
        }
    }

    // Resolve the generated unary overload once and only when requested. Some custom
    // clients supply only the original blocking CallOptions overload.
    private Func<object, CallOptions, Task<IMessage>> BindAsyncCall()
    {
        var requestType = _rpcMethod.GetParameters()[0].ParameterType;
        var method = _serviceClient.GetType().GetMethod(
            _rpcMethod.Name + "Async", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            [requestType, typeof(CallOptions)]);
        if (method == null || !method.ReturnType.IsGenericType ||
            method.ReturnType.GetGenericTypeDefinition() != typeof(AsyncUnaryCall<>))
            throw new NotSupportedException(
                $"Async requests require a unary {_rpcMethod.Name}Async(request, CallOptions) method.");

        var binder = typeof(GrpcProtocol).GetMethod(nameof(BindUnary), BindingFlags.NonPublic | BindingFlags.Instance)!
            .MakeGenericMethod(requestType, method.ReturnType.GenericTypeArguments[0]);
        return (Func<object, CallOptions, Task<IMessage>>)binder.Invoke(this, [method])!;
    }

    private Func<object, CallOptions, Task<IMessage>> BindUnary<TRequest, TResponse>(MethodInfo method)
        where TResponse : IMessage
    {
        var call = method.CreateDelegate<Func<TRequest, CallOptions, AsyncUnaryCall<TResponse>>>(_serviceClient);
        return async (body, options) =>
        {
            if (body is not TRequest request)
                throw new ArgumentException($"Expected a request of type {typeof(TRequest)}.");
            using var pending = call(request, options);
            return await pending.ResponseAsync.ConfigureAwait(false);
        };
    }

    /// <summary>Await one generated unary RPC using the same deadline as <see cref="Transact"/>.</summary>
    /// <param name="dataToSend">A typed protobuf request.</param>
    /// <returns>The timestamped input and response. An expired deadline yields a null response.</returns>
    /// <exception cref="NotSupportedException">The client has no matching unary async method.</exception>
    /// <qaas-docs group="Framework APIs" subgroup="Protocols" />
    public async Task<Tuple<DetailedData<object>, DetailedData<object>?>> TransactAsync(Data<object> dataToSend)
    {
        ObjectDisposedException.ThrowIf(_channel == null, this);
        var body = dataToSend.Body ?? throw new ArgumentException(
            "A data item's body is null, can't send it as a proto msg using grpc");
        var call = _asyncCall.Value;
        var started = DateTime.UtcNow;
        try
        {
            var result = await call(body, new CallOptions(deadline: DateTime.UtcNow + _timeout)).ConfigureAwait(false);
            var received = DateTime.UtcNow;
            return new(dataToSend.CloneDetailed(started), new() { Body = result, Timestamp = received });
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.DeadlineExceeded)
        {
            _logger.LogDebug("Timeout exceeded when performing a grpc request, no response saved");
            return new(dataToSend.CloneDetailed(started), null);
        }
        catch (RpcException error)
        {
            // The blocking overload invokes the generated client through MethodInfo.Invoke.
            throw new TargetInvocationException(error);
        }
    }

    /// <summary>Close the channel once, after the last call on this client.</summary>
    public ValueTask DisposeAsync()
    {
        var channel = Interlocked.Exchange(ref _channel, null);
        return channel == null ? ValueTask.CompletedTask : new ValueTask(channel.ShutdownAsync());
    }

    /// <summary>Adapter for Runner's synchronous action disposal contract.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <inheritdoc />
    public SerializationType? GetInputCommunicationSerializationType() => SerializationType.ProtobufMessage;

    /// <inheritdoc />
    public SerializationType? GetOutputCommunicationSerializationType() => SerializationType.ProtobufMessage;


    public Tuple<DetailedData<object>, DetailedData<object>?> Transact(Data<object> dataToSend)
    {
        ObjectDisposedException.ThrowIf(_channel == null, this);
        // Send data
        var requestUtcTime = DateTime.UtcNow;
        IMessage? responseData;
        try
        {
            responseData = (IMessage?)_rpcMethod.Invoke(_serviceClient, [
                dataToSend.Body ?? throw new ArgumentException(
                    "A data item's body is null, can't send it as a proto msg using grpc"),
                new CallOptions(deadline: DateTime.UtcNow + _timeout)
            ]);
        }
        catch (TargetInvocationException e)
        {
            if (e.InnerException is not RpcException { StatusCode: StatusCode.DeadlineExceeded })
                throw;
            _logger.LogDebug("Timeout exceeded when performing a grpc request, no response saved");
            return new Tuple<DetailedData<object>, DetailedData<object>?>(
                dataToSend.CloneDetailed(requestUtcTime), null)!;
        }

        var responseUtcTime = DateTime.UtcNow;

        return new Tuple<DetailedData<object>, DetailedData<object>?>(dataToSend.CloneDetailed(requestUtcTime),
            new()
            {
                Body = responseData,
                Timestamp = responseUtcTime
            })!;
    }
}