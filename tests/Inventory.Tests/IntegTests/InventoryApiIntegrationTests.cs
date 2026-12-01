
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Inventory.Clients;
using Inventory.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Inventory.Tests;

public class InventoryApiIntegrationTests
{
    private const string Endpoint = "/api/inventory/summary";

    // 1. Entire application pipeline, including recovery from 429.
    [Fact]
    public async Task Summary_ValidPagesWithOverlapAnd429_ReturnsCorrectData()
    {
        var attempts = new ConcurrentDictionary<int, int>();

        using var factory = CreateFactory(attempts, (page, attempt) =>
        {
            if (page == 6 && attempt == 1)
                return RateLimited();

            return PageResponse(page);
        });

        using var client = CreateClient(factory);

        var response = await client.GetAsync(Endpoint);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());

        var categories = json.RootElement
            .GetProperty("categories")
            .EnumerateArray()
            .ToArray();

        Assert.Equal(2, categories.Length);

        // 157 upstream records, one out-of-stock record excluded.
        var ids = categories
            .SelectMany(category => category
                .GetProperty("items")
                .EnumerateArray()
                .Select(item => item.GetProperty("id").GetInt32()))
            .ToArray();

        Assert.Equal(156, ids.Length);
        Assert.Equal(156, ids.Distinct().Count());
        Assert.DoesNotContain(1157, ids);

        foreach (var category in categories)
        {
            Assert.Equal(
                78,
                category.GetProperty("availableRecordCount").GetInt32());

            Assert.Equal(
                1560m,
                category.GetProperty("totalInventoryValue").GetDecimal());
        }

        // 7 pages plus one retry on page 6.
        Assert.Equal(2, attempts[6]);
        Assert.Equal(8, attempts.Values.Sum());
    }

    // 2. Conflicting boundary records must fail the whole endpoint.
    [Fact]
    public async Task Summary_ConflictingBoundaryRecord_Returns502()
    {
        var attempts = new ConcurrentDictionary<int, int>();

        using var factory = CreateFactory(
            attempts,
            (page, _) => PageResponse(page, conflictingBoundary: true));

        using var client = CreateClient(factory);

        var response = await client.GetAsync(Endpoint);

        Assert.Equal(
            HttpStatusCode.BadGateway,
            response.StatusCode);
    }

    // 3. Exhausted 429 retries must fail, not return partial data.
    [Fact]
    public async Task Summary_Persistent429_Returns502()
    {
        var attempts = new ConcurrentDictionary<int, int>();

        using var factory = CreateFactory(
            attempts,
            (_, _) => RateLimited());

        using var client = CreateClient(factory);

        var response = await client.GetAsync(Endpoint);

        Assert.Equal(
            HttpStatusCode.BadGateway,
            response.StatusCode);

        // Initial request + 3 retries.
        Assert.Equal(4, attempts[1]);
    }

    // ---------- Integration-test infrastructure ----------

    private static WebApplicationFactory<Program> CreateFactory(
        ConcurrentDictionary<int, int> attempts,
        Func<int, int, HttpResponseMessage> respond)
    {
        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    // Replace only the upstream client registration.
                    // The real ASP.NET app and all other services remain.
                    services.RemoveAll<IInventoryApiClient>();

                    services
                        .AddHttpClient<IInventoryApiClient, InventoryApiClient>(
                            http =>
                            {
                                http.BaseAddress = new Uri(
                                    "https://fake-upstream.invalid/");
                            })
                        .ConfigurePrimaryHttpMessageHandler(() =>
                            new StubHandler(request =>
                            {
                                var query = System.Web.HttpUtility
                                    .ParseQueryString(
                                        request.RequestUri!.Query);

                                int page = int.Parse(query["page"]!);

                                int attempt = attempts.AddOrUpdate(
                                    page,
                                    1,
                                    (_, count) => count + 1);

                                return respond(page, attempt);
                            }));
                });
            });
    }

    private static HttpClient CreateClient(
        WebApplicationFactory<Program> factory)
    {
        return factory.CreateClient(
            new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });
    }

    private static HttpResponseMessage RateLimited()
    {
        var response = new HttpResponseMessage(
            HttpStatusCode.TooManyRequests);

        // Retry immediately in tests, without real delays.
        response.Headers.RetryAfter =
            new RetryConditionHeaderValue(TimeSpan.Zero);

        return response;
    }

    private static HttpResponseMessage PageResponse(
        int page,
        bool conflictingBoundary = false)
    {
        const int totalRecords = 157;
        const int pageSize = 25;
        const int totalPages = 7;

        int offset = (page - 1) * pageSize;
        int count = Math.Min(pageSize, totalRecords - offset);

        var records = Enumerable.Range(1001 + offset, count)
            .Select(CreateRecord)
            .ToList();

        // Two identical boundary overlaps.
        if (page is 2 or 4)
        {
            var duplicate = CreateRecord(1000 + offset);

            if (conflictingBoundary && page == 2)
                duplicate.Price = 999m;

            records.Insert(0, duplicate);
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                records,
                page,
                pageSize,
                totalPages,
                totalRecords
            })
        };
    }

    private static InventoryRecord CreateRecord(int id)
    {
        return new InventoryRecord
        {
            Id = id,
            Name = $"Item {id}",
            Category = id % 2 == 0
                ? " ELECTRONICS "
                : "toys",
            Price = 10m,
            Quantity = id == 1157 ? 0 : 2,
            LastUpdated = new DateTimeOffset(
                2026, 9, 1, 0, 0, 0, TimeSpan.Zero)
        };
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
