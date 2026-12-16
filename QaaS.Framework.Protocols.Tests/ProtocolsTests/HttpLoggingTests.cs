using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Http;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class HttpLoggingTests
{
    private sealed class RecordingLogger(LogLevel minimum) : ILogger
    {
        public List<(LogLevel Level, string Message)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }

    private sealed class RetryHandler(bool recover, bool rejectDuplicate = false) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Assert.That(request.Content?.Headers.ContentLength, Is.EqualTo(3));
            Assert.That(request.Headers.GetValues("X-Id"), Is.EqualTo(new[] { "order" }));
            Assert.That(request.RequestUri?.AbsolutePath, Is.EqualTo("/retry"));
            return Requests.Count switch
            {
                1 => throw new TaskCanceledException("timeout"),
                2 when rejectDuplicate => new HttpResponseMessage(HttpStatusCode.Conflict),
                2 => throw new HttpRequestException("transient"),
                _ when !recover => throw new TaskCanceledException("timeout"),
                _ => new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([4]) }
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            return Send(request, cancellationToken);
        }
    }

    private static HttpProtocol RetryProtocol(RecordingLogger logger, RetryHandler handler, int? attempts)
    {
        var config = new HttpTransactorConfig
        {
            BaseAddress = "http://127.0.0.1",
            Method = HttpMethods.Post,
            Route = "retry",
            MessageSendRetriesIntervalMs = 1,
            RequestHeaders = new Dictionary<string, string> { ["X-Id"] = "order" }
        };
        if (attempts is int limit)
            config.Retries = limit;
        var protocol = new HttpProtocol(config, logger, TimeSpan.FromSeconds(5));
        var field = typeof(HttpProtocol).GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var original = (HttpClient)field.GetValue(protocol)!;
        var transport = new HttpClient(handler, disposeHandler: false) { BaseAddress = original.BaseAddress };
        original.Dispose();
        field.SetValue(protocol, transport);
        return protocol;
    }

    [Test]
    public async Task Transact_TimedOutPost_OnlyRetriesWhenConfiguredAndStopsOnConflict(
        [Values] bool asynchronous, [Values] bool retry)
    {
        var logger = new RecordingLogger(LogLevel.Warning);
        using var handler = new RetryHandler(recover: false, rejectDuplicate: true);
        using var protocol = RetryProtocol(logger, handler, retry ? 3 : null);
        var request = new Data<object> { Body = new byte[] { 1, 2, 3 } };

        var result = asynchronous ? await protocol.TransactAsync(request) : protocol.Transact(request);

        Assert.That(handler.Requests, Has.Count.EqualTo(retry ? 2 : 1));
        if (retry)
            Assert.That(result.Item2?.MetaData?.Http?.StatusCode, Is.EqualTo(409));
        else
            Assert.That(result.Item2, Is.Null);
        var warning = logger.Messages.Single(m => m.Level == LogLevel.Warning);
        Assert.That(warning.Message, Does.Contain(retry ? "attempt 1/3" : "final attempt"));
    }

    [Test]
    public async Task Transact_RetriesWithNewRequestsAndKeepsTheOriginalInput(
        [Values] bool asynchronous, [Values] bool recover)
    {
        var logger = new RecordingLogger(LogLevel.Debug);
        using var handler = new RetryHandler(recover);
        using var protocol = RetryProtocol(logger, handler, 3);

        var request = new Data<object> { Body = new byte[] { 1, 2, 3 } };
        var result = asynchronous ? await protocol.TransactAsync(request) : protocol.Transact(request);

        Assert.That(handler.Requests.Distinct().Count(), Is.EqualTo(3));
        Assert.That(result.Item1.Body, Is.SameAs(request.Body));
        Assert.That(result.Item1.Timestamp, Is.Not.Null);
        if (recover)
        {
            Assert.That(result.Item2?.Body, Is.EqualTo(new byte[] { 4 }));
            Assert.That(result.Item2?.MetaData?.Http?.StatusCode, Is.EqualTo(201));
        }
        else
            Assert.That(result.Item2, Is.Null);
        var warnings = logger.Messages.Where(m => m.Level == LogLevel.Warning).ToArray();
        Assert.That(warnings, Has.Length.EqualTo(recover ? 2 : 3));
        Assert.That(warnings[0].Message, Does.Contain("timed out on attempt 1/3"));
        Assert.That(warnings[1].Message, Does.Contain("failed on attempt 2/3"));
        if (!recover)
            Assert.That(warnings[2].Message, Does.Contain("final attempt"));
    }

    [Test]
    public void Resolve_RejectsNullQueryValuesAndPreservesTokensOutsideThePath()
    {
        var endpoint = new Uri("https://example.test");
        var badQuery = new Http { QueryParameters = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                """{"bad":null}""") };
        var error = Assert.Throws<ArgumentException>(() =>
            HttpRequestUriResolver.Resolve(endpoint, endpoint.AbsoluteUri, badQuery));
        Assert.That(error!.ParamName, Is.EqualTo("metadata"));
        Assert.That(error.Message, Does.Contain("bad"));

        var tokens = new Http { PathParameters = new Dictionary<string, string> { ["id"] = "77" } };
        var result = HttpRequestUriResolver.Resolve(endpoint, "https://example.test?token={id}", tokens);
        Assert.That(result.Query, Is.EqualTo("?token=%7Bid%7D"));
    }

    [TestCase(LogLevel.Debug)]
    [TestCase(LogLevel.Information)]
    [TestCase(LogLevel.Warning)]
    [TestCase(LogLevel.Debug, true)]
    [TestCase(LogLevel.Information, true)]
    [TestCase(LogLevel.Warning, true)]
    public async Task Transact_RespectsEnabledLevels_AndReadsCurrentRouteAndHeaders(LogLevel level, bool asynchronous = false)
    {
        using var portFinder = new TcpListener(IPAddress.Loopback, 0);
        portFinder.Start();
        var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
        portFinder.Stop();

        using var listener = new HttpListener();
        var origin = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add(origin + "/");
        listener.Start();
        var logger = new RecordingLogger(level);
        var config = new HttpTransactorConfig
        {
            BaseAddress = "http://127.0.0.1",
            Port = port,
            Method = HttpMethods.Post,
            Route = "one?a=1",
            RequestHeaders = new Dictionary<string, string> { ["X-Test"] = "first" }
        };
        using var protocol = new HttpProtocol(config, logger, TimeSpan.FromSeconds(5));
        var captured = new List<(string?, string?)>();

        async Task Reply()
        {
            var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(8));
            captured.Add((context.Request.RawUrl, context.Request.Headers["X-Test"]));
            context.Response.StatusCode = 204;
            context.Response.AppendHeader("X-Answers", "left");
            context.Response.AppendHeader("X-Answers", "right");
            context.Response.ContentType = "text/plain";
            context.Response.Close();
        }

        foreach (var index in Enumerable.Range(0, 5))
        {
            if (index == 2)
            {
                config.Route = "two?b=2";
                config.RequestHeaders["X-Test"] = "second";
            }

            var reply = Reply();
            var request = new Data<object>
            {
                Body = Array.Empty<byte>(),
                MetaData = index == 3
                    ? new MetaData
                    {
                        Http = new Http
                        {
                            Uri = new Uri(origin + "/override"),
                            RequestHeaders = new Dictionary<string, string> { ["X-Test"] = "item" }
                        }
                    }
                    : null
            };
            var result = asynchronous ? await protocol.TransactAsync(request) : protocol.Transact(request);
            await reply;
            var response = result.Item2?.MetaData?.Http;
            Assert.That(response?.StatusCode, Is.EqualTo(204));
            Assert.That(response?.Headers?["Content-Type"], Is.EqualTo("text/plain"));
            Assert.That(response?.ResponseHeaders?["X-Answers"], Is.EqualTo("left,right"));
            Assert.That(response?.TrailingHeaders, Is.Empty);
            Assert.That(result.Item2?.Body, Is.EqualTo(Array.Empty<byte>()));
            Assert.That(result.Item2?.Timestamp, Is.Not.Null);
        }

        Assert.That(captured, Is.EqualTo(new[]
        {
            ("/one?a=1","first"), ("/one?a=1","first"), ("/two?b=2","second"),
            ("/override","item"), ("/two?b=2","second")
        }));
        Assert.That(logger.Messages.All(item => item.Level >= level), Is.True);
        var information = logger.Messages.Where(m => m.Level == LogLevel.Information).ToArray();
        Assert.That(information, Has.Length.EqualTo(level <= LogLevel.Information ? 5 : 0));
        Assert.That(information.All(item => item.Message.Contains("204")), Is.True);
        Assert.That(logger.Messages.Count(m => m.Level == LogLevel.Debug),
            level == LogLevel.Debug ? Is.GreaterThanOrEqualTo(5) : Is.Zero);
    }

    [Test]
    public void Resolve_UsesCurrentQueryValuesAndPreservesEscapedCharacters()
    {
        var endpoint = new Uri("https://example.test/base/");
        var query = new Dictionary<string, string> { ["a&b"] = "x + y" };
        var metadata = new Http { QueryParameters = query };
        const string route = "https://example.test/base/path%2Fsegment?key=0#tab";

        var first = HttpRequestUriResolver.Resolve(endpoint, route, metadata);
        query["a&b"] = "2=3";
        query["q"] = string.Empty;
        var second = HttpRequestUriResolver.Resolve(endpoint, route, metadata);
        query.Clear();
        var last = HttpRequestUriResolver.Resolve(endpoint, route, metadata);

        Assert.That(first.AbsoluteUri, Is.EqualTo("https://example.test/base/path%2Fsegment?key=0&a%26b=x%20%2B%20y#tab"));
        Assert.That(second.AbsoluteUri, Is.EqualTo("https://example.test/base/path%2Fsegment?key=0&a%26b=2%3D3&q=#tab"));
        Assert.That(last.AbsoluteUri, Is.EqualTo(route));
    }

    [TestCase("orders/{id}/{id}", "orders/A%2FB/A%2FB")]
    [TestCase("{id}{id}", "A%2FBA%2FB")]
    [TestCase("orders/{{id}}", "orders/%7BA%2FB%7D")]
    [TestCase("orders/%7Bid%7D", "orders/%7Bid%7D")]
    [TestCase("orders/{id}?x={id}#fragment", "orders/A%2FB?x=%7Bid%7D#fragment")]
    public void Resolve_ReplacesOnlyCompletePathTokens(string route, string expected)
    {
        var endpoint = new Uri("https://example.test/");
        var metadata = new Http
        {
            Route = route,
            PathParameters = new Dictionary<string, string> { ["id"] = "A/B" },
        };
        var result = HttpRequestUriResolver.Resolve(endpoint, endpoint.AbsoluteUri, metadata);

        Assert.That(result.AbsoluteUri, Is.EqualTo(endpoint.AbsoluteUri + expected));
    }
}
