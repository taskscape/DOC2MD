using System.Globalization;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;

/// <summary>
/// Retries transient Azure Document Intelligence failures inside the HTTP pipeline.
/// </summary>
/// <remarks>
/// Retries run in the pipeline because the SDK's long-running operation treats an error
/// response from a status check as the final outcome of the analysis.
/// </remarks>
internal sealed class AzureTransientRetry : RetryPolicy
{
    internal const int DefaultMaxAttempts = 5;
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(16);
    private readonly int _maxRetries;

    /// <summary>
    /// Creates a retry policy with exponential backoff and jitter.
    /// </summary>
    /// <param name="maxAttempts">The maximum number of attempts, including the first try.</param>
    /// <param name="delayStrategy">Optional delay strategy used by tests to avoid real waiting.</param>
    internal AzureTransientRetry(int maxAttempts = DefaultMaxAttempts, DelayStrategy? delayStrategy = null)
        : base(ToMaxRetries(maxAttempts), delayStrategy ?? DelayStrategy.CreateExponentialDelayStrategy(InitialBackoff, MaxBackoff))
    {
        _maxRetries = ToMaxRetries(maxAttempts);
    }

    /// <inheritdoc />
    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        message.SetProperty(typeof(AzureTransientRetry), 0);
        base.Process(message, pipeline);
    }

    /// <inheritdoc />
    public override ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        message.SetProperty(typeof(AzureTransientRetry), 0);
        return base.ProcessAsync(message, pipeline);
    }

    /// <inheritdoc />
    protected override bool ShouldRetry(HttpMessage message, Exception? exception)
    {
        var retries = message.TryGetProperty(typeof(AzureTransientRetry), out var value) && value is int count ? count : 0;
        if (retries >= _maxRetries)
        {
            return false;
        }

        var transient = exception is not null
            ? !message.CancellationToken.IsCancellationRequested && IsTransient(exception)
            : message.HasResponse
                && IsTransientStatus(message.Response.Status)
                && !(GetRetryAfter(message.Response) > MaxRetryAfter);
        if (transient)
        {
            message.SetProperty(typeof(AzureTransientRetry), retries + 1);
        }

        return transient;
    }

    /// <inheritdoc />
    protected override ValueTask<bool> ShouldRetryAsync(HttpMessage message, Exception? exception) =>
        new(ShouldRetry(message, exception));

    /// <summary>
    /// Polls a started long-running Azure operation until it completes.
    /// </summary>
    /// <typeparam name="T">The long-running operation result type.</typeparam>
    /// <param name="operation">The started operation.</param>
    /// <param name="tier">The Azure tier that determines the minimum polling interval.</param>
    /// <param name="delayAsync">Optional delay function used by tests to avoid real waiting.</param>
    /// <returns>The completed operation result.</returns>
    internal static async Task<T> WaitForCompletionAsync<T>(
        Operation<T> operation,
        AzureDocumentIntelligenceTier tier,
        Func<TimeSpan, Task>? delayAsync = null)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(operation);
        delayAsync ??= static delay => Task.Delay(delay);
        var minimumPollDelay = GetPollDelay(tier);

        while (!operation.HasCompleted)
        {
            await delayAsync(GetNextPollDelay(minimumPollDelay, operation.GetRawResponse())).ConfigureAwait(false);
            await operation.UpdateStatusAsync().ConfigureAwait(false);
        }

        if (!operation.HasValue)
        {
            throw new RequestFailedException(operation.GetRawResponse());
        }

        return operation.Value;
    }

    /// <summary>
    /// Determines whether an exception represents a transient Azure or network failure.
    /// </summary>
    /// <param name="exception">The failure to classify.</param>
    /// <returns><see langword="true"/> when the call is safe to retry.</returns>
    internal static bool IsTransient(Exception exception) =>
        exception switch
        {
            // Azure.Core reports transport failures such as connection resets with status 0.
            RequestFailedException { Status: 0, InnerException: { } inner } => IsTransient(inner),
            RequestFailedException requestFailed => IsTransientStatus(requestFailed.Status),
            HttpRequestException => true,
            IOException => true,
            TimeoutException => true,
            // The policy only consults this when the caller has not cancelled, so this is a network timeout.
            OperationCanceledException => true,
            _ => false
        };

    /// <summary>
    /// Determines whether an HTTP status is commonly retried for Azure Document Intelligence.
    /// </summary>
    /// <param name="status">The HTTP status code.</param>
    /// <returns><see langword="true"/> for timeout, throttling, and server-side failures.</returns>
    internal static bool IsTransientStatus(int status) =>
        status is 408 or 429 or 500 or 502 or 503 or 504;

    /// <summary>
    /// Selects a polling interval that stays within the configured Azure tier's request limits.
    /// </summary>
    /// <param name="tier">The Azure Document Intelligence pricing tier.</param>
    /// <returns>The delay to use before and between status polls.</returns>
    internal static TimeSpan GetPollDelay(AzureDocumentIntelligenceTier tier) =>
        tier == AzureDocumentIntelligenceTier.FreeF0
            ? TimeSpan.FromSeconds(2)
            : TimeSpan.FromSeconds(1);

    /// <summary>
    /// Returns the larger of the minimum polling interval and the delay requested by the service.
    /// </summary>
    /// <param name="minimumDelay">The tier-based polling interval.</param>
    /// <param name="response">The latest response from the long-running operation.</param>
    /// <returns>The delay before the next status poll.</returns>
    internal static TimeSpan GetNextPollDelay(TimeSpan minimumDelay, Response? response)
    {
        var retryAfter = GetRetryAfter(response);
        return retryAfter > minimumDelay ? retryAfter.Value : minimumDelay;
    }

    /// <summary>
    /// Reads the service-requested delay from an Azure response.
    /// </summary>
    /// <param name="response">The response to inspect.</param>
    /// <returns>The requested delay, or <see langword="null"/> when none was supplied.</returns>
    internal static TimeSpan? GetRetryAfter(Response? response)
    {
        if (response is null)
        {
            return null;
        }

        if ((response.Headers.TryGetValue("retry-after-ms", out var milliseconds)
                || response.Headers.TryGetValue("x-ms-retry-after-ms", out milliseconds))
            && long.TryParse(milliseconds, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMilliseconds))
        {
            return TimeSpan.FromMilliseconds(Math.Min(parsedMilliseconds, int.MaxValue));
        }

        return response.Headers.TryGetValue("Retry-After", out var header)
            ? ParseRetryAfter(header, DateTimeOffset.UtcNow)
            : null;
    }

    /// <summary>
    /// Parses a Retry-After header value expressed as seconds or as an HTTP date.
    /// </summary>
    /// <param name="value">The header value.</param>
    /// <param name="now">The current time used for HTTP date values.</param>
    /// <returns>The requested delay, or <see langword="null"/> when the value is invalid.</returns>
    internal static TimeSpan? ParseRetryAfter(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, int.MaxValue));
        }

        if (DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
        {
            var delay = date - now;
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }

        return null;
    }

    private static int ToMaxRetries(int maxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
        return maxAttempts - 1;
    }
}
