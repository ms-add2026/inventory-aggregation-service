
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Inventory.Clients;
using Xunit;

namespace Inventory.Tests;

public class InventoryApiClientTests
{
    private const string ValidPageJson = """
        {
            "records": [
                {
                    "id": 1001,
                    "name": "Test Item",
                    "category": "Electronics",
                    "price": 10.50,
                    "quantity": 3,
                    "lastUpdated": "2026-09-01T00:00:00Z"
                }
            ],
            "page": 1,
            "pageSize": 25,
            "totalPages": 1,
            "totalRecords": 1
        }
        """;

    // ============================================================
    // GROUP 4: HTTP FAILURES & RETRY RESILIENCE
    // ============================================================

    // TEST 1: A transient 429 followed by success.
    [Fact]
    public async Task GetPageAsync_429Then200_RetriesSuccessfully()
    {
        // First request: 429
        // Second request: 200
        var handler = new FakeHttpHandler(attempt =>
            attempt == 1
                ? RateLimited(0)
                : Success());

        using var httpClient = CreateHttpClient(handler);
        var client = new InventoryApiClient(httpClient);

        var result = await client.GetPageAsync(1, 25);

        Assert.Single(result.Records);
        Assert.Equal(1001, result.Records[0].Id);
        Assert.Equal(2, handler.RequestCount);
    }

    // TEST 2: Stop after the maximum retry count.
    [Fact]
    public async Task GetPageAsync_Repeated429_StopsAfterMaxRetries()
    {
        // Every attempt returns HTTP 429.
        var handler = new FakeHttpHandler(_ => RateLimited(0));

        using var httpClient = CreateHttpClient(handler);
        var client = new InventoryApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetPageAsync(1, 25));

        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            exception.StatusCode);

        // One initial request + three retries.
        Assert.Equal(4, handler.RequestCount);
    }

    // TEST 3: Non-retryable client errors must fail immediately.
    [Fact]
    public async Task GetPageAsync_Http400_DoesNotRetry()
    {
        var handler = new FakeHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.BadRequest));

        using var httpClient = CreateHttpClient(handler);
        var client = new InventoryApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetPageAsync(1, 25));

        Assert.Equal(
            HttpStatusCode.BadRequest,
            exception.StatusCode);

        Assert.Equal(1, handler.RequestCount);
    }

    // TEST 4: Cancellation interrupts a long Retry-After wait.
    [Fact]
    public async Task GetPageAsync_CanceledDuringRetryWait_StopsImmediately()
    {
        // Server requests a 60-second retry delay.
        var handler = new FakeHttpHandler(_ => RateLimited(10));

        using var httpClient = CreateHttpClient(handler);
        var client = new InventoryApiClient(httpClient);

        using var cts = new CancellationTokenSource();

        // Cancel after 100 ms; don't actually wait 60 seconds.
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetPageAsync(1, 25, cts.Token));

        // Cancellation must prevent another HTTP request.
        Assert.Equal(1, handler.RequestCount);
    }



    // TEST 5: Exponential backoff when Retry-After is missing.
    [Fact]
    public async Task GetPageAsync_NoRetryAfter_UsesExponentialBackoff()
    {
        var delays = new List<TimeSpan>();

        // First 3 requests return 429; fourth succeeds.
        var handler = new FakeHttpHandler(attempt =>
            attempt <= 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : Success());

        using var httpClient = CreateHttpClient(handler);

        var client = new InventoryApiClient(
            httpClient,
            delayAsync: (delay, ct) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
            jitterSample: () => 0.5); // Produces jitter factor 1.0

        var result = await client.GetPageAsync(1, 25);

        Assert.Single(result.Records);
        Assert.Equal(4, handler.RequestCount);

        Assert.Equal(
            new[]
            {
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromMilliseconds(1000),
                TimeSpan.FromMilliseconds(2000)
            },
            delays);
    }

    // TEST 6: Retry-After overrides exponential backoff.
    [Fact]
    public async Task GetPageAsync_RetryAfter_TakesPriority()
    {
        var delays = new List<TimeSpan>();

        var handler = new FakeHttpHandler(attempt =>
            attempt == 1 ? RateLimited(7) : Success());

        using var httpClient = CreateHttpClient(handler);

        var client = new InventoryApiClient(
            httpClient,
            delayAsync: (delay, ct) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await client.GetPageAsync(1, 25);

        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(
            new[] { TimeSpan.FromSeconds(7) },
            delays);
    }

    // TEST 7: Never exceed the configured retry-wait budget.
    [Fact]
    public async Task GetPageAsync_RetryAfterExceedsBudget_FailsWithoutRetry()
    {
        var delays = new List<TimeSpan>();

        var handler = new FakeHttpHandler(_ => RateLimited(60));

        using var httpClient = CreateHttpClient(handler);

        var options = Microsoft.Extensions.Options.Options.Create(
            new InventoryRetryOptions
            {
                MaxTotalRetryWaitMs = 1000
            });

        var client = new InventoryApiClient(
            httpClient,
            options,
            delayAsync: (delay, ct) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetPageAsync(1, 25));

        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            exception.StatusCode);

        Assert.Equal(1, handler.RequestCount);
        Assert.Empty(delays);
    }
    // ============================================================
    // SHARED HTTP TEST HELPERS
    // ============================================================

    private static HttpClient CreateHttpClient(
        HttpMessageHandler handler)
    {
        return new HttpClient(handler)
        {
            // No network call is made to this address.
            BaseAddress = new Uri("https://example.test/")
        };
    }

    private static HttpResponseMessage Success()
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                ValidPageJson,
                Encoding.UTF8,
                "application/json")
        };
    }

    private static HttpResponseMessage RateLimited(int retryAfterSeconds)
    {
        var response = new HttpResponseMessage(
            HttpStatusCode.TooManyRequests);

        response.Headers.RetryAfter =
            new RetryConditionHeaderValue(
                TimeSpan.FromSeconds(retryAfterSeconds));

        return response;
    }

    // Allows each HTTP request to return a scripted response.
    // RequestCount lets us verify retry behavior.
    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<int, HttpResponseMessage> _responseFactory;
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        public FakeHttpHandler(
            Func<int, HttpResponseMessage> responseFactory)
        {
            _responseFactory = responseFactory;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int attempt = Interlocked.Increment(
                ref _requestCount);

            return Task.FromResult(
                _responseFactory(attempt));
        }
    }




}
