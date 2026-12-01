
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Inventory.Clients;
using Inventory.Services;
using Xunit;

namespace Inventory.Tests;

public class InventoryRetrievalIntegrationTests
{
    [Fact]
    public async Task Retrieval_BoundaryOverlapsAndTransient429_Returns157UniqueRecords()
    {
        // Track how often each page is requested.
        var attempts = new ConcurrentDictionary<int, int>();

        using var handler = new StubHandler(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(
                request.RequestUri!.Query);

            int page = int.Parse(query["page"]!);

            int attempt = attempts.AddOrUpdate(
                page, 1, (_, previous) => previous + 1);

            // Simulate a transient rate limit on page 6.
            if (page == 6 && attempt == 1)
            {
                var limited = new HttpResponseMessage(
                    HttpStatusCode.TooManyRequests);

                limited.Headers.RetryAfter =
                    new RetryConditionHeaderValue(TimeSpan.Zero);

                return limited;
            }

            const int totalRecords = 157;
            const int pageSize = 25;

            int offset = (page - 1) * pageSize;
            int count = Math.Min(
                pageSize, totalRecords - offset);

            var ids = Enumerable
                .Range(1001 + offset, count)
                .ToList();

            // Simulate the exact boundary overlap pattern
            // observed in the upstream staging API.
            if (page == 2 || page == 4)
            {
                ids.Insert(0, 1000 + offset);
            }

            var records = ids.Select(id => new
            {
                id,
                name = $"Item {id}",
                category = "Electronics",
                price = 10.50m,
                quantity = 3,
                lastUpdated = "2026-09-01T00:00:00Z"
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    records,
                    page,
                    pageSize,
                    totalPages = 7,
                    totalRecords
                })
            };
        });

        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://example.invalid/")
        };

        // Both production components are real.
        var apiClient = new InventoryApiClient(httpClient);
        var retrievalService = new InventoryRetrievalService(apiClient);

        // Exercise the actual client and retrieval logic together.
        var result = await retrievalService.GetAllRecordsAsync();

        // All 157 records must be present, unique, and ordered.
        Assert.Equal(157, result.Count);
        Assert.Equal(157, result.Select(r => r.Id).Distinct().Count());
        Assert.Equal(
            Enumerable.Range(1001, 157),
            result.Select(r => r.Id));

        // Page 6 was retried once after HTTP 429.
        Assert.Equal(2, attempts[6]);

        // Seven pages + one retry = eight HTTP attempts.
        Assert.Equal(8, attempts.Values.Sum());
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage>
            _respond;

        public StubHandler(
            Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult(_respond(request));
        }
    }
}
