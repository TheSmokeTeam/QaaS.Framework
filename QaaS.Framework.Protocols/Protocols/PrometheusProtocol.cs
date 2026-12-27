using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using QaaS.Framework.SDK.Session.DataObjects;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Prometheus;
using QaaS.Framework.Serialization;


namespace QaaS.Framework.Protocols.Protocols;

public class PrometheusProtocol : IFetcher
{
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static readonly JsonSerializerOptions ResponseOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly PrometheusFetcherConfig _fetcherConfig;
    private readonly ILogger _logger;


    // Request URL building constants
    private const string QueryRangeApiTemplate =
        "{0}/api/v1/query_range?query={1}&start={2}&end={3}&step={4}ms&timeout={5}ms";

    // Response content parsing constants
    private const string MatrixResultType = "matrix", SuccessfulStatus = "success";

    // Body building constants
    private const string VectorValueArrayJsonKey = "value", VectorMetricJsonKey = "metric";

    public PrometheusProtocol(PrometheusFetcherConfig fetcherConfig, ILogger logger)
    {
        _fetcherConfig = fetcherConfig;
        _logger = logger;
    }


    public IEnumerable<DetailedData<object>> Collect(DateTime collectionStartTimeUtc,
        DateTime collectionEndTimeUtc)
    {
        var queryRequestUri = string.Format(QueryRangeApiTemplate, _fetcherConfig.Url,
            Uri.EscapeDataString(_fetcherConfig.Expression!), collectionStartTimeUtc.ToString("o"),
            collectionEndTimeUtc.ToString("o"), _fetcherConfig.SampleIntervalMs, _fetcherConfig.TimeoutMs);
        var body = HttpGetResultBodyAsString(queryRequestUri);
        MatrixResult matrixResult;
        try
        {
            matrixResult = JsonSerializer.Deserialize<MatrixResult>(body, ResponseOptions) ?? throw new ArgumentException(
                "Prometheus query range API response could nt be deserialized, received null when trying to deserialize it");
        }
        catch (Exception)
        {
            _logger.LogCritical("Failed to deserialize prometheus query range API result");
            throw;
        }

        var resultStatus = matrixResult.Status;
        if (resultStatus != SuccessfulStatus)
            throw new Exception($"Received the query status `{resultStatus}`" +
                                $" when executing the query `{_fetcherConfig.Expression}` " +
                                $"on prometheus query_range API.\n {body}.");

        return ParseResult(matrixResult, _fetcherConfig.AllowFractionalTimestamps).OrderBy(data => data.Timestamp);
    }

    public SerializationType? GetSerializationType() => SerializationType.Json;

    /// <summary>
    /// Performs an http get request on the given request URI and returns the result's body as a string
    /// </summary>
    protected virtual string HttpGetResultBodyAsString(string queryRequestUri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, queryRequestUri);
        using var timeoutCancellationTokenSource =
            new CancellationTokenSource(TimeSpan.FromMilliseconds(_fetcherConfig.TimeoutMs));

        if (!string.IsNullOrWhiteSpace(_fetcherConfig.ApiKey))
            request.Headers.Add("apikey", _fetcherConfig.ApiKey);

        using var response = SharedHttpClient.SendAsync(request, timeoutCancellationTokenSource.Token)
            .GetAwaiter()
            .GetResult();
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Received response from prometheus query_range API - {HttpResponse}",
                response.ToString());
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Http request status code is not successful," +
                                           $" its `{response.StatusCode}` and the returned content is `{body}` ");
        return body;
    }

    /// <summary>
    /// Parses the following result that is given as a matrix -
    /// "result": [{"metric": {...}, "values": [ [unix_timestamp,"sample_value"], ...]}, ...]
    /// </summary>
    private static IEnumerable<DetailedData<object>> ParseResult(MatrixResult matrixResult,
        bool allowFractionalTimestamps)
    {
        var resultType = matrixResult.Data.ResultType;

        if (resultType != MatrixResultType)
            throw new ArgumentOutOfRangeException(nameof(matrixResult.Data.ResultType), resultType,
                $"Result type not supported - query_range API only support {MatrixResultType} result type");

        foreach (var result in matrixResult.Data.Result)
        {
            var metricLabels = result.Metric;

            foreach (var valueArray in result.Values)
            {
                if (!TryGetTimestamp(valueArray[0], allowFractionalTimestamps, out var timestamp))
                    throw new ArgumentException(allowFractionalTimestamps
                        ? "Expected Unix seconds in decimal notation with at most seven fractional digits of precision."
                        :
                        "Could not parse first item of value array in prometheus matrix response values to " +
                        "type `long`, this field represents the Timestamp of the prometheus value and without it " +
                        "the prometheus values cannot be returned!");

                yield return new DetailedData<object>
                {
                    Body = new JsonObject
                    {
                        { VectorMetricJsonKey, JsonValue.Create(metricLabels) },
                        { VectorValueArrayJsonKey, JsonValue.Create(valueArray[1]) }
                    },
                    Timestamp = timestamp
                };
            }
        }
    }

    private static bool TryGetTimestamp(object value, bool allowFractional, out DateTime timestamp)
    {
        timestamp = default;
        if (value is JsonElement { ValueKind: JsonValueKind.Number } number)
        {
            if (number.TryGetInt64(out var seconds))
            {
                timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds).DateTime;
                return true;
            }

            if (!allowFractional)
                return false;

            // Check the original digits before conversion. Floating point can lose ticks at
            // current epoch values, and decimal parsing can round very small fractions to zero.
            var raw = JsonMarshal.GetRawUtf8Value(number);
            var point = raw.IndexOf((byte)'.');
            if (point < 0 || raw[(point + 1)..].TrimEnd((byte)'0').Length > 7 ||
                raw.ContainsAny((byte)'e', (byte)'E') || !number.TryGetDecimal(out var time) ||
                time < DateTimeOffset.MinValue.ToUnixTimeSeconds() ||
                time >= DateTimeOffset.MaxValue.ToUnixTimeSeconds() + 1)
                return false;

            timestamp = DateTimeOffset.UnixEpoch.AddTicks((long)(time * TimeSpan.TicksPerSecond)).DateTime;
            return true;
        }

        // Some compatible backends encode whole seconds as JSON strings.
        if (!long.TryParse(value.ToString(), out var quotedSeconds))
            return false;

        timestamp = DateTimeOffset.FromUnixTimeSeconds(quotedSeconds).DateTime;
        return true;
    }
}
