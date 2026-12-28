using Azure;

/// <summary>
/// Retries Azure Document Intelligence calls that fail with transient service or network errors.
/// </summary>
internal static class AzureTransientRetry
{
    internal const int DefaultMaxAttempts = 5;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(16);

    /// <summary>
    /// Executes an Azure operation, retrying only transient failures with backoff.
    /// </summary>
    /// <typeparam name="T">The operation result type.</typeparam>
    /// <param name="operation">The Azure call to execute.</param>
    /// <param name="maxAttempts">The maximum number of attempts, including the first try.</param>
    /// <param name="delayAsync">Optional delay function used by tests to avoid real waiting.</param>
    /// <returns>The successful operation result.</returns>
    internal static Task<T> ExecuteAsync<T>(Func<Task<T>> operation) =>
        ExecuteAsync(operation, DefaultMaxAttempts, delayAsync: null);

    /// <summary>
    /// Executes an Azure operation, retrying only transient failures with backoff.
    /// </summary>
    /// <typeparam name="T">The operation result type.</typeparam>
    /// <param name="operation">The Azure call to execute.</param>
    /// <param name="maxAttempts">The maximum number of attempts, including the first try.</param>
    /// <param name="delayAsync">Optional delay function used by tests to avoid real waiting.</param>
    /// <returns>The successful operation result.</returns>
    internal static async Task<T> ExecuteAsync<T>(
        Func<Task<T>> operation,
        int maxAttempts,
        Func<TimeSpan, Task>? delayAsync)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
        delayAsync ??= static delay => Task.Delay(delay);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (Exception exception) when (IsTransient(exception) && attempt < maxAttempts)
            {
                await delayAsync(ComputeDelay(attempt, exception)).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("Azure retry loop completed without returning a result.");
    }

    /// <summary>
    /// Determines whether an exception represents a transient Azure or network failure.
    /// </summary>
    /// <param name="exception">The failure to classify.</param>
    /// <returns><see langword="true"/> when the call is safe to retry.</returns>
    internal static bool IsTransient(Exception exception) =>
        exception switch
        {
            RequestFailedException requestFailed => IsTransientStatus(requestFailed.Status),
            HttpRequestException => true,
            IOException => true,
            TimeoutException => true,
            TaskCanceledException canceled when canceled.InnerException is TimeoutException => true,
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
    /// Computes the delay before the next attempt, honoring Retry-After when present.
    /// </summary>
    /// <param name="failedAttempt">The one-based attempt that just failed.</param>
    /// <param name="exception">The transient failure.</param>
    /// <returns>The delay to wait before retrying.</returns>
    internal static TimeSpan ComputeDelay(int failedAttempt, Exception exception)
    {
        if (exception is RequestFailedException requestFailed)
        {
            var retryAfter = TryGetRetryAfter(requestFailed);
            if (retryAfter is not null)
            {
                return retryAfter.Value;
            }
        }

        var exponentialSeconds = Math.Min(MaxBackoff.TotalSeconds, Math.Pow(2, failedAttempt - 1));
        var jitterMilliseconds = Random.Shared.Next(0, 250);
        return TimeSpan.FromSeconds(exponentialSeconds) + TimeSpan.FromMilliseconds(jitterMilliseconds);
    }

    /// <summary>
    /// Selects a polling interval that stays within the configured Azure tier's request limits.
    /// </summary>
    /// <param name="tier">The Azure Document Intelligence pricing tier.</param>
    /// <returns>The delay to use before and between status polls.</returns>
    internal static TimeSpan GetPollDelay(AzureDocumentIntelligenceTier tier) =>
        tier == AzureDocumentIntelligenceTier.FreeF0
            ? TimeSpan.FromSeconds(2)
            : TimeSpan.FromSeconds(1);

    private static TimeSpan? TryGetRetryAfter(RequestFailedException exception)
    {
        var response = exception.GetRawResponse();
        if (response is null)
        {
            return null;
        }

        if (!response.Headers.TryGetValue("Retry-After", out var header)
            && !response.Headers.TryGetValue("retry-after", out header))
        {
            return null;
        }

        if (!int.TryParse(header, out var seconds) || seconds < 0)
        {
            return null;
        }

        var delay = TimeSpan.FromSeconds(seconds);
        return delay > MaxRetryAfter ? MaxRetryAfter : delay;
    }
}
