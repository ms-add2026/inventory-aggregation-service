
using System.Net;
using System.Text.Json;
using Inventory.Models;
using Microsoft.Extensions.Options;

namespace Inventory.Clients;

public sealed class InventoryApiClient : IInventoryApiClient
{
    private readonly HttpClient _httpClient;
    private readonly InventoryRetryOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<double> _jitterSample;

    public InventoryApiClient(
        HttpClient httpClient,
        IOptions<InventoryRetryOptions>? retryOptions = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<double>? jitterSample = null)
    {
        _httpClient = httpClient;
        _options = retryOptions?.Value ?? new InventoryRetryOptions();
        _delayAsync = delayAsync ?? Task.Delay;
        _jitterSample = jitterSample ?? (() => Random.Shared.NextDouble());
    }

    public async Task<InventoryPageResponse> GetPageAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page));

        if (pageSize is < 1 or > 25)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        var endpoint = $"api/records?page={page}&pageSize={pageSize}";
        var totalWait = TimeSpan.Zero;

        var waitBudget = TimeSpan.FromMilliseconds(
            _options.MaxTotalRetryWaitMs);

        for (int attempt = 0; attempt <= _options.MaxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TimeSpan retryDelay;

            using (var response = await _httpClient.GetAsync(
                endpoint, cancellationToken))
            {
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(
                        cancellationToken);

                    return JsonSerializer.Deserialize<InventoryPageResponse>(
                        json, JsonSerializerOptions.Web)
                        ?? throw new JsonException(
                            "Inventory API returned an invalid response.");
                }

                // Only 429 is retryable under this policy.
                if (response.StatusCode != HttpStatusCode.TooManyRequests
                    || attempt == _options.MaxRetries)
                {
                    throw new HttpRequestException(
                        $"Inventory API returned HTTP {(int)response.StatusCode}",
                        null,
                        response.StatusCode);
                }

                retryDelay = GetRetryDelay(response, attempt);
            }

            // Never retry earlier than Retry-After permits.
            // If it exceeds our remaining wait budget, fail immediately.
            if (retryDelay > waitBudget - totalWait)
            {
                throw new HttpRequestException(
                    "Inventory API rate limit exceeds the retry wait budget.",
                    null,
                    HttpStatusCode.TooManyRequests);
            }

            await _delayAsync(retryDelay, cancellationToken);
            totalWait += retryDelay;
        }

        throw new InvalidOperationException(
            "Unexpected inventory retry loop termination.");
    }

    private TimeSpan GetRetryDelay(
        HttpResponseMessage response,
        int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter?.Delta is { } delta)
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;

        if (retryAfter?.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero
                ? remaining
                : TimeSpan.Zero;
        }

        // Exponential backoff with +/-20% jitter.
        double baseMs = _options.BaseDelayMs * Math.Pow(2, attempt);
        double factor = 0.8 + _jitterSample() * 0.4;

        double delayMs = Math.Min(
            _options.MaxFallbackDelayMs,
            baseMs * factor);

        return TimeSpan.FromMilliseconds(delayMs);
    }
}