# Inventory Aggregation Service

A .NET 10 ASP.NET Core API that retrieves inventory from a paginated upstream service, validates the full dataset, and returns per-category inventory summaries.

## Functional requirements

- Retrieve all inventory records from the paginated upstream API.
- Exclude out-of-stock records and group available items by normalized category.
- Calculate total inventory value, available record count, and the most recently updated item for each category.
- Validate pagination and duplicate records, and handle upstream rate limiting without returning incomplete results.

## Setup and run

From the repository root:

```bash
dotnet restore Inventory.slnx
dotnet user-secrets set "InventoryApi:ApiKey" "<YOUR_API_KEY>" --project Inventory.Api
dotnet run --project Inventory.Api --launch-profile http
```

The API runs locally at `http://localhost:5163`. In a second terminal:

```bash
curl -i http://localhost:5163/api/inventory/summary
```

The endpoint returns JSON with a `categories` array. Each category contains `category`, `totalInventoryValue`, `availableRecordCount`, `mostRecentlyUpdated` (ID, name, timestamp), and `items` (the records used for its calculations).

The upstream base URL is configured under `InventoryApi:BaseUrl` in `Inventory.Api/appsettings.json`. To override settings without editing files, use environment variables with double underscores, such as `InventoryApi__BaseUrl` and `InventoryApi__ApiKey`. Do not commit credentials. .NET user secrets are intended for local development; use your deployment environment's secret management in production.

## Tests

```bash
dotnet test Inventory.slnx
```

The xUnit suite covers aggregation, pagination validation, duplicate detection, HTTP errors, `429` retries, retry budgets, and the API endpoint. HTTP clients are stubbed in automated tests, so the suite does not require an API key or access to the staging service. A live request using the command above serves as a separate manual smoke test.

## Design

- **`InventoryApiClient`** uses a typed `HttpClient` registered with `IHttpClientFactory`. It handles authenticated upstream requests and retry behavior.
- **`InventoryRetrievalService`** fetches page 1 to establish pagination metadata, then fetches the remaining pages with bounded concurrency. It validates pagination metadata and record counts before returning the complete dataset.
- **`InventoryAggregationService`** contains the category calculations without an HTTP dependency, making it straightforward to unit test.
- **`Program.cs`** registers services and exposes `GET /api/inventory/summary`. Upstream HTTP and data-validation failures return an appropriate error response rather than a partial summary.

This separation keeps API transport, dataset validation, and business rules independent.

## Data rules and assumptions

- Uses a page size of **25**, the upstream API's maximum.
- Records with `quantity == 0` are excluded from all category calculations and from the returned items.
- Category grouping trims surrounding whitespace and compares names case-insensitively. Response category labels use title case; the original category string remains unchanged inside each returned item.
- Inventory value uses `decimal` arithmetic: **sum of `price × quantity`**. The available record count is a count of records, not a sum of units.
- The most recently updated record is selected by `lastUpdated`; ties are broken by the lowest record ID. Categories and their items are returned in deterministic order.

### Key Point
- The upstream API has been observed returning an identical record at an adjacent page boundary. The service accepts a single extra record at the start of a page **only if it exactly matches the previous page's final record**. Conflicting, misplaced, or otherwise duplicated IDs are rejected. It also rejects missing records and inconsistent pagination metadata rather than silently returning incomplete results.

## Retry behavior and performance

Only HTTP `429 Too Many Requests` is retried, up to **three retries**. The client honors `Retry-After` when supplied, supporting both duration and date forms. Otherwise it uses exponential backoff starting at 500 ms with ±20% jitter and a 5-second per-attempt fallback cap. Total scheduled retry waiting is limited to 20 seconds per page; an excessive server-directed delay causes a failure rather than an earlier retry.

Remaining pages are fetched concurrently, subject to the configured `InventoryRetrieval:MaxConcurrentRequests` limit. The Development logging configuration enables structured page-level timings, response statuses, retry strategies, and wait durations without logging the API key or response payloads.

During a staging run, pages 6 and 7 returned `429` with a server-directed **10-second `Retry-After`**. Both waits overlapped, so the total request took about 11 seconds rather than 20. The observed delay came primarily from upstream rate limiting, not aggregation work.

### Assumptions and Known Limitations

- **Pagination:** The upstream API's pagination metadata is assumed to be authoritative. Identical overlaps at adjacent page boundaries are handled; conflicting duplicates or incomplete results cause the request to fail.
- **Rate limiting:** Requests honor the upstream `Retry-After` header, with bounded retries and exponential backoff as a fallback. High upstream latency can therefore affect response time.
- **Caching:** Each request retrieves the complete dataset to ensure fresh results. With more time, a short-lived cache could reduce repeated upstream requests, provided the freshness requirements allow it.