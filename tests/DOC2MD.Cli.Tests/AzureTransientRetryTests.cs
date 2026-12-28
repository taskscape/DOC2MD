using System.Net;
using System.Text;
using Azure;
using Azure.AI.DocumentIntelligence;
using Azure.Core;
using Azure.Core.Pipeline;
using Xunit;

public sealed class AzureTransientRetryTests
{
    [Theory]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(404, false)]
    public void IsTransient_ClassifiesAzureStatusCodes(int status, bool expected)
    {
        var exception = new RequestFailedException(status, "test");

        Assert.Equal(expected, AzureTransientRetry.IsTransient(exception));
        Assert.Equal(expected, AzureTransientRetry.IsTransientStatus(status));
    }

    [Fact]
    public void IsTransient_TreatsNetworkFailuresAsRetryable()
    {
        Assert.True(AzureTransientRetry.IsTransient(new HttpRequestException("connection reset")));
        Assert.True(AzureTransientRetry.IsTransient(new IOException("broken pipe")));
        Assert.False(AzureTransientRetry.IsTransient(new InvalidOperationException("permanent")));
    }

    [Fact]
    public void IsTransient_ClassifiesWrappedTransportFailures()
    {
        var wrapped = new RequestFailedException("connection reset", new HttpRequestException("reset"));

        Assert.Equal(0, wrapped.Status);
        Assert.True(AzureTransientRetry.IsTransient(wrapped));
        Assert.False(AzureTransientRetry.IsTransient(new RequestFailedException("unknown")));
    }

    [Fact]
    public void GetPollDelay_UsesALongerIntervalForTheFreeTier()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), AzureTransientRetry.GetPollDelay(AzureDocumentIntelligenceTier.FreeF0));
        Assert.Equal(TimeSpan.FromSeconds(1), AzureTransientRetry.GetPollDelay(AzureDocumentIntelligenceTier.StandardS0));
    }

    [Fact]
    public void ParseRetryAfter_AcceptsSecondsAndHttpDates()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromSeconds(120), AzureTransientRetry.ParseRetryAfter("120", now));
        Assert.Equal(TimeSpan.FromSeconds(30), AzureTransientRetry.ParseRetryAfter("Mon, 28 Dec 2026 12:00:30 GMT", now));
        Assert.Equal(TimeSpan.Zero, AzureTransientRetry.ParseRetryAfter("Mon, 28 Dec 2026 11:59:00 GMT", now));
        Assert.Null(AzureTransientRetry.ParseRetryAfter("soon", now));
    }

    [Fact]
    public void ClientOptions_UseTheTransientRetryPolicy()
    {
        var clientOptions = DocumentConversion.CreateDocumentIntelligenceClientOptions();

        Assert.IsType<AzureTransientRetry>(clientOptions.RetryPolicy);
    }

    [Fact]
    public async Task Analyze_RetriesSubmissionAndPollingIndependently()
    {
        var handler = new ScriptedHandler(
            Error(HttpStatusCode.TooManyRequests, "0"),
            Accepted("4"),
            Error(HttpStatusCode.TooManyRequests, "0"),
            Status("running", "3"),
            Status("succeeded"));
        var delays = new List<TimeSpan>();

        var result = await RunAsync(handler, delays);

        Assert.Equal("hello", result.Content);
        Assert.Equal(["POST", "POST", "GET", "GET", "GET"], handler.Methods);
        Assert.Equal([TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(3)], delays);
    }

    [Fact]
    public async Task Analyze_DoesNotResubmitWhenPollingRetriesAreExhausted()
    {
        var responses = new List<Func<HttpResponseMessage>> { Accepted("1") };
        responses.AddRange(Enumerable.Repeat(Error(HttpStatusCode.TooManyRequests, "0"), AzureTransientRetry.DefaultMaxAttempts));
        var handler = new ScriptedHandler([.. responses]);

        var exception = await Assert.ThrowsAsync<RequestFailedException>(() => RunAsync(handler, []));

        Assert.Equal(429, exception.Status);
        Assert.Equal(1, handler.Methods.Count(method => method == "POST"));
        Assert.Equal(AzureTransientRetry.DefaultMaxAttempts, handler.Methods.Count(method => method == "GET"));
    }

    [Fact]
    public async Task Analyze_DoesNotRetryPermanentFailures()
    {
        var handler = new ScriptedHandler(Error(HttpStatusCode.BadRequest, null));

        var exception = await Assert.ThrowsAsync<RequestFailedException>(() => RunAsync(handler, []));

        Assert.Equal(400, exception.Status);
        Assert.Single(handler.Methods);
    }

    [Fact]
    public async Task Analyze_SurfacesFailureWhenRetryAfterExceedsBudget()
    {
        var handler = new ScriptedHandler(Error(HttpStatusCode.TooManyRequests, "120"));

        var exception = await Assert.ThrowsAsync<RequestFailedException>(() => RunAsync(handler, []));

        Assert.Equal(429, exception.Status);
        Assert.Single(handler.Methods);
    }

    [Fact]
    public async Task Analyze_RetriesTransportFailuresFromTheSdk()
    {
        var handler = new ScriptedHandler(
            () => throw new HttpRequestException("connection reset"),
            Accepted("1"),
            Status("succeeded"));

        var result = await RunAsync(handler, []);

        Assert.Equal("hello", result.Content);
        Assert.Equal(["POST", "POST", "GET"], handler.Methods);
    }

    [Fact]
    public async Task Analyze_RetriesNetworkTimeouts()
    {
        var handler = new ScriptedHandler(Accepted("1"), Status("succeeded")) { TimeOutFirstRequest = true };

        var result = await RunAsync(handler, [], networkTimeout: TimeSpan.FromMilliseconds(100));

        Assert.Equal("hello", result.Content);
        Assert.Equal(["POST", "POST", "GET"], handler.Methods);
    }

    private static async Task<AnalyzeResult> RunAsync(
        ScriptedHandler handler,
        List<TimeSpan> delays,
        TimeSpan? networkTimeout = null)
    {
        var clientOptions = DocumentConversion.CreateDocumentIntelligenceClientOptions();
        clientOptions.Transport = new HttpClientTransport(handler);
        clientOptions.RetryPolicy = new AzureTransientRetry(delayStrategy: DelayStrategy.CreateFixedDelayStrategy(TimeSpan.Zero));
        if (networkTimeout is not null)
        {
            clientOptions.Retry.NetworkTimeout = networkTimeout.Value;
        }

        var client = new DocumentIntelligenceClient(new Uri("https://example.test"), new AzureKeyCredential("key"), clientOptions);
        var analyzeOptions = new AnalyzeDocumentOptions("prebuilt-layout", BinaryData.FromString("pdf"));
        var operation = await client.AnalyzeDocumentAsync(WaitUntil.Started, analyzeOptions);

        return await AzureTransientRetry.WaitForCompletionAsync(
            operation,
            AzureDocumentIntelligenceTier.StandardS0,
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
    }

    private static Func<HttpResponseMessage> Error(HttpStatusCode status, string? retryAfter) => () =>
    {
        var response = Json(status, """{"error":{"code":"Error","message":"failed"}}""");
        if (retryAfter is not null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        }

        return response;
    };

    private static Func<HttpResponseMessage> Accepted(string retryAfter) => () =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent(string.Empty) };
        response.Headers.TryAddWithoutValidation(
            "Operation-Location",
            "https://example.test/documentintelligence/documentModels/prebuilt-layout/analyzeResults/1?api-version=2024-11-30");
        response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return response;
    };

    private static Func<HttpResponseMessage> Status(string status, string? retryAfter = null) => () =>
    {
        var response = Json(
            HttpStatusCode.OK,
            $$"""{"status":"{{status}}","createdDateTime":"2026-12-28T12:00:00Z","lastUpdatedDateTime":"2026-12-28T12:00:00Z","analyzeResult":{"apiVersion":"2024-11-30","modelId":"prebuilt-layout","stringIndexType":"textElements","content":"hello","pages":[]} }""");
        if (retryAfter is not null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        }

        return response;
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class ScriptedHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int _next;

        public List<string> Methods { get; } = [];

        public bool TimeOutFirstRequest { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method.Method);
            if (TimeOutFirstRequest && Methods.Count == 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var response = responses[_next++]();
            response.RequestMessage = request;
            return response;
        }
    }
}
