using System.Net;
using Azure;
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
    public async Task ExecuteAsync_RetriesTransientFailuresThenSucceeds()
    {
        var attempts = 0;

        var result = await AzureTransientRetry.ExecuteAsync(
            () =>
            {
                attempts++;
                if (attempts < 3)
                {
                    throw new RequestFailedException(429, "throttled");
                }

                return Task.FromResult("ok");
            },
            maxAttempts: 5,
            delayAsync: _ => Task.CompletedTask);

        Assert.Equal("ok", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotRetryPermanentFailures()
    {
        var attempts = 0;

        var exception = await Assert.ThrowsAsync<RequestFailedException>(() =>
            AzureTransientRetry.ExecuteAsync<string>(
                () =>
                {
                    attempts++;
                    throw new RequestFailedException(400, "bad request");
                },
                maxAttempts: 5,
                delayAsync: _ => Task.CompletedTask));

        Assert.Equal(400, exception.Status);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task ExecuteAsync_RethrowsTheLastTransientFailureAfterExhaustingAttempts()
    {
        var attempts = 0;

        var exception = await Assert.ThrowsAsync<RequestFailedException>(() =>
            AzureTransientRetry.ExecuteAsync<string>(
                () =>
                {
                    attempts++;
                    throw new RequestFailedException((int)HttpStatusCode.TooManyRequests, "still throttled");
                },
                maxAttempts: 3,
                delayAsync: _ => Task.CompletedTask));

        Assert.Equal(429, exception.Status);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void GetPollDelay_UsesALongerIntervalForTheFreeTier()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), AzureTransientRetry.GetPollDelay(AzureDocumentIntelligenceTier.FreeF0));
        Assert.Equal(TimeSpan.FromSeconds(1), AzureTransientRetry.GetPollDelay(AzureDocumentIntelligenceTier.StandardS0));
    }
}
