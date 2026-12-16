using System.Net.Http.Headers;
using JWT.Builder;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Http;
using QaaS.Framework.Protocols.Extentions;
using QaaS.Framework.SDK.Extensions;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.Protocols.Protocols;

public class HttpProtocol : ITransactor, IDisposable
{
    private readonly ILogger _logger;
    private readonly HttpClient _httpClient;
    private readonly HttpTransactorConfig _transactorConfiguration;
    private readonly string _initialRoute;
    private volatile string? _configuredAddress;
    private volatile Uri? _configuredUri;
    private bool _disposed;
    public HttpMethods Method;

    public HttpProtocol(HttpTransactorConfig configuration, ILogger logger, TimeSpan timeout)
    {
        _logger = logger;
        Method = configuration.Method;
        _transactorConfiguration = configuration;
        _initialRoute = configuration.Route;
        var baseAddress = new UriBuilder(configuration.BaseAddress!);
        if (configuration.Port is { } port)
            baseAddress.Port = port;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMilliseconds(timeout.TotalMilliseconds),
            BaseAddress = baseAddress.Uri,
        };

        if (configuration.JwtAuth != null)
            AddJwtAuthByConfig(configuration.JwtAuth);
    }

    /// <summary>
    /// Generating and adding a JWT as a Bearer authorization header
    /// </summary>
    private void AddJwtAuthByConfig(JwtAuthConfig jwtAuthConfig)
    {
        if (!jwtAuthConfig.BuildJwtConfig)
        {
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                jwtAuthConfig.HttpAuthScheme.ToString(),
                jwtAuthConfig.Secret
            );
            return;
        }

        var builder = JwtBuilder
            .Create()
            .WithAlgorithm(HttpExtentions.GetJwtAlgorithmFromJwtEnum(jwtAuthConfig.JwtAlgorithm))
            .WithSecret(jwtAuthConfig.Secret!);
        if (jwtAuthConfig.HierarchicalClaims == null)
        {
            foreach (var claim in jwtAuthConfig.Claims)
            {
                builder.AddClaim(claim.Key, claim.Value);
            }
        }
        else
        {
            var claims = HttpExtentions.GetClaimsFromHierarchicalClaims(
                jwtAuthConfig.HierarchicalClaims
            );
            foreach (var claim in claims)
            {
                builder.AddClaim(claim.Key, claim.Value);
            }
        }

        var token = builder.Encode();
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            jwtAuthConfig.HttpAuthScheme.ToString(),
            token
        );
    }

    private (Data<byte[]> Request, string Uri) Prepare(Data<object> dataToSend)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var requestUri = GetConfiguredAddress();
        var request = dataToSend.CastObjectData<byte[]>();
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug(
                "Preparing HTTP {HttpMethod} with configured fallback {RequestUri}. Configured retries: {RetryCount}. Effective attempts: {AttemptCount}. Payload bytes: {PayloadLength}.",
                Method,
                requestUri,
                _transactorConfiguration.Retries,
                Math.Max(1, _transactorConfiguration.Retries),
                request.Body?.Length ?? 0
            );
        return (request, requestUri);
    }

    // Keep validation at request time. The public configuration can be updated
    // between calls, so cache only the original route and never per-item values.
    private string GetConfiguredAddress()
    {
        var route = _transactorConfiguration.Route;
        if (route == _initialRoute && _configuredAddress is { } address)
            return address;

        var result = HttpRequestUriResolver.JoinRoute(_httpClient.BaseAddress!, route);
        if (route == _initialRoute)
            _configuredAddress = result;
        return result;
    }

    private Uri GetRequestUri(string fallback, Http? metadata)
    {
        if (metadata?.Uri != null || metadata?.Route != null || metadata?.PathParameters != null
            || metadata?.QueryParameters != null || fallback != _configuredAddress)
            return HttpRequestUriResolver.Resolve(_httpClient.BaseAddress!, fallback, metadata);

        return _configuredUri ??= HttpRequestUriResolver.Resolve(_httpClient.BaseAddress!, fallback, null);
    }

    public SerializationType? GetInputCommunicationSerializationType() => null;

    public SerializationType? GetOutputCommunicationSerializationType() => null;

    public void Dispose()
    {
        if (_disposed)
            return;

        _httpClient.Dispose();
        _disposed = true;
    }

    /// <inheritdoc />
    public Tuple<DetailedData<object>, DetailedData<object>?> Transact(Data<object> dataToSend)
    {
        var (data, uri) = Prepare(dataToSend);
        var started = DateTime.UtcNow;
        var attempts = Math.Max(1, _transactorConfiguration.Retries);
        for (var attempt = 1; ; attempt++)
        {
            using var request = CreateRequest(data, uri);
            LogAttempt(request, attempt, attempts);
            try
            {
                // Send buffers the whole body before it returns. Keep the synchronous
                // contract and only read the already buffered content here.
                using var response = _httpClient.Send(request);
                var received = LogResponse(request, response);
                var bytes = response.Content.ReadAsByteArrayAsync().ConfigureAwait(false).GetAwaiter().GetResult();
                return new(dataToSend.CloneDetailed(started), Capture(request, response, bytes, received));
            }
            catch (Exception error) when (error is TaskCanceledException or HttpRequestException)
            {
                if (!ShouldRetry(error, request, attempt, attempts))
                    return new(dataToSend.CloneDetailed(started), null);
            }

            Thread.Sleep(TimeSpan.FromMilliseconds(_transactorConfiguration.MessageSendRetriesIntervalMs));
        }
    }

    /// <summary>Send one buffered request without occupying a worker during I/O or retry delays.</summary>
    /// <param name="dataToSend">A byte array and optional request overrides.</param>
    /// <returns>The timestamped request and response, or a null response after the last transport failure.</returns>
    /// <remarks>HTTP status codes are responses. Only a timeout or transport failure is retried.</remarks>
    /// <qaas-docs group="Framework APIs" subgroup="Protocols" />
    public async Task<Tuple<DetailedData<object>, DetailedData<object>?>> TransactAsync(Data<object> dataToSend)
    {
        var (data, uri) = Prepare(dataToSend);
        var started = DateTime.UtcNow;
        var attempts = Math.Max(1, _transactorConfiguration.Retries);
        for (var attempt = 1; ; attempt++)
        {
            using var request = CreateRequest(data, uri);
            LogAttempt(request, attempt, attempts);
            try
            {
                using var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
                var received = LogResponse(request, response);
                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                return new(dataToSend.CloneDetailed(started), Capture(request, response, bytes, received));
            }
            catch (Exception error) when (error is TaskCanceledException or HttpRequestException)
            {
                if (!ShouldRetry(error, request, attempt, attempts))
                    return new(dataToSend.CloneDetailed(started), null);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(_transactorConfiguration.MessageSendRetriesIntervalMs))
                .ConfigureAwait(false);
        }
    }

    private void LogAttempt(HttpRequestMessage request, int attempt, int attempts)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug(
                "Sending HTTP {HttpMethod} request to {RequestUri} on attempt {Attempt}/{TotalAttempts}.",
                request.Method, request.RequestUri, attempt, attempts);
    }

    private DateTime LogResponse(HttpRequestMessage request, HttpResponseMessage response)
    {
        var received = DateTime.UtcNow;
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation(
                "HTTP {HttpMethod} request to {RequestUri} completed with status {StatusCode}.",
                request.Method, request.RequestUri, (int)response.StatusCode);
        return received;
    }

    private bool ShouldRetry(Exception error, HttpRequestMessage request, int attempt, int attempts)
    {
        if (attempt == attempts)
        {
            _logger.LogWarning(error,
                error is TaskCanceledException
                    ? "HTTP {HttpMethod} request to {RequestUri} timed out on the final attempt."
                    : "HTTP {HttpMethod} request to {RequestUri} failed on the final attempt.",
                request.Method, request.RequestUri);
            return false;
        }

        _logger.LogWarning(error,
            error is TaskCanceledException
                ? "HTTP {HttpMethod} request to {RequestUri} timed out on attempt {Attempt}/{TotalAttempts}. Retrying after {RetryDelayMs} ms."
                : "HTTP {HttpMethod} request to {RequestUri} failed on attempt {Attempt}/{TotalAttempts}. Retrying after {RetryDelayMs} ms.",
            request.Method, request.RequestUri, attempt, attempts, _transactorConfiguration.MessageSendRetriesIntervalMs);
        return true;
    }

    private static DetailedData<object> Capture(HttpRequestMessage request, HttpResponseMessage response,
        byte[] bytes, DateTime received) => new()
    {
        Body = bytes,
        MetaData = new MetaData
        {
            Http = new Http
            {
                Uri = response.RequestMessage?.RequestUri ?? request.RequestUri,
                Method = response.RequestMessage?.Method.Method ?? request.Method.Method,
                StatusCode = (int?)response.StatusCode,
                ReasonPhrase = response.ReasonPhrase,
                Version = response.Version.ToString(),
                Headers = CaptureHeaders(response.Content.Headers),
                ResponseHeaders = CaptureHeaders(response.Headers),
                TrailingHeaders = CaptureHeaders(response.TrailingHeaders),
            },
        },
        Timestamp = received,
    };

    private static Dictionary<string, string> CaptureHeaders(HttpHeaders headers)
    {
        // Only use the raw count for capacity. Enumerate the parsed values to preserve
        // the existing header formatting, ordering and comma joining behavior.
        var result = new Dictionary<string, string>(headers.NonValidated.Count);
        foreach (var (name, values) in headers)
            result.Add(name, string.Join(",", values));
        return result;
    }

    /// <summary>
    /// Builds a fresh request from the current payload and metadata-derived headers for each attempt.
    /// </summary>
    private HttpRequestMessage CreateRequest(Data<byte[]> data, string requestUri)
    {
        var requestData = new HttpRequestMessage(
            data.MetaData?.Http?.Method is { } method ? new HttpMethod(method) : GetHttpMethod(),
            GetRequestUri(requestUri, data.MetaData?.Http)
        )
        {
            Content = new ByteArrayContent(data.Body ?? []),
        };

        try
        {
            return AddHeadersToRequest(
                requestData,
                data.MetaData?.Http?.Headers ?? _transactorConfiguration.Headers,
                data.MetaData?.Http?.RequestHeaders ?? _transactorConfiguration.RequestHeaders
            );
        }
        catch
        {
            requestData.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Adds headers to the given content.
    /// </summary>
    private HttpRequestMessage AddHeadersToRequest(
        HttpRequestMessage message,
        IDictionary<string, string>? contentHeaders,
        IDictionary<string, string>? requestHeaders
    )
    {
        if (contentHeaders == null && requestHeaders == null)
            return message;
        // Add Content Headers
        foreach (var key in contentHeaders?.Keys ?? Enumerable.Empty<string>())
            message.Content?.Headers.Add(key, contentHeaders?[key]);
        // Add Request Headers
        foreach (var key in requestHeaders?.Keys ?? Enumerable.Empty<string>())
            message.Headers.Add(key, requestHeaders?[key]);
        return message;
    }

    private HttpMethod GetHttpMethod()
    {
        return Method switch
        {
            HttpMethods.Post => HttpMethod.Post,
            HttpMethods.Put => HttpMethod.Put,
            HttpMethods.Get => HttpMethod.Get,
            HttpMethods.Delete => HttpMethod.Delete,
            HttpMethods.Head => HttpMethod.Head,
            HttpMethods.Patch => HttpMethod.Patch,
            HttpMethods.Options => HttpMethod.Options,
            _ => throw new ArgumentOutOfRangeException(
                $"Invalid Http Method - {Method}, selected while retrieving Method from configuration"
            ),
        };
    }
}
