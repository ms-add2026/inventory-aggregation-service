
using Inventory.Clients;
using Inventory.Models;

namespace Inventory.Services;

public sealed class InventoryRetrievalService
{
    private const int PageSize = 25;
    private readonly int _maxConcurrentRequests;

    private readonly IInventoryApiClient _client;

    public InventoryRetrievalService(
        IInventoryApiClient client,
        int maxConcurrentRequests = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentRequests);

        _client = client;
        _maxConcurrentRequests = maxConcurrentRequests;
    }

    public async Task<IReadOnlyList<InventoryRecord>> GetAllRecordsAsync(
        CancellationToken cancellationToken = default)
    {
        // Page #1 establishes the pagination metadata.
        var firstPage = await _client.GetPageAsync(1, PageSize, cancellationToken);

        if (firstPage is null)
            throw new InvalidDataException("First inventory page is null.");

        ValidatePage(
            firstPage, 1, PageSize,
            firstPage.TotalPages, firstPage.TotalRecords);

        int totalPages = firstPage.TotalPages;
        int totalRecords = firstPage.TotalRecords;

        var pages = new InventoryPageResponse?[totalPages];
        pages[0] = firstPage;

        // Fetch remaining pages concurrently, with bounded parallelism.
        await Parallel.ForEachAsync(
            Enumerable.Range(2, totalPages - 1),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = _maxConcurrentRequests,
                CancellationToken = cancellationToken
            },
            async (pageNumber, ct) =>
            {
                var response = await _client.GetPageAsync(
                    pageNumber, PageSize, ct);

                ValidatePage(response, pageNumber, PageSize,
                                        totalPages, totalRecords);

                pages[pageNumber - 1] = response;
            });

        var allRecords = new List<InventoryRecord>(totalRecords);
        var seenIds = new HashSet<int>();

        // Process pages in logical order.
        for (int i = 0; i < pages.Length; i++)
        {
            var page = pages[i] ??
                throw new InvalidDataException(
                    $"Missing inventory page {i + 1}.");

            int expectedCount = (int)Math.Clamp(
                (long)totalRecords - (long)i * PageSize,
                0, PageSize);

            int startIndex = 0;

            // Allow one identical record overlapping adjacent page boundaries.
            if (page.Records.Count == expectedCount + 1)
            {
                if (i == 0)
                    throw new InvalidDataException(
                        "First page contains an unexpected extra record.");

                var previousPage = pages[i - 1] ??
                    throw new InvalidDataException(
                        $"Missing inventory page {i}.");

                var previousLast = previousPage.Records.LastOrDefault();
                var currentFirst = page.Records[0];

                if (previousLast is null ||
                    currentFirst is null ||
                    !AreIdentical(previousLast, currentFirst))
                {
                    throw new InvalidDataException(
                        $"Page {i + 1} contains an invalid boundary overlap.");
                }

                // Skip the verified duplicate, not any other record.
                startIndex = 1;
            }

            // Unique count per page.
            if (page.Records.Count - startIndex != expectedCount)
            {
                throw new InvalidDataException(
                    $"Page {i + 1}: expected {expectedCount} records, " +
                    $"received {page.Records.Count - startIndex}.");
            }

            for (int j = startIndex; j < page.Records.Count; j++)
            {
                var record = page.Records[j];

                if (record is null)
                    throw new InvalidDataException(
                        $"Null record found on page {i + 1}.");

                // Reject all duplicates other than the verified boundary copy.
                if (!seenIds.Add(record.Id))
                    throw new InvalidDataException(
                        $"Duplicate inventory ID: {record.Id}.");

                allRecords.Add(record);
            }
        }

        if (allRecords.Count != totalRecords)
        {
            throw new InvalidDataException(
                $"Expected {totalRecords} records, " +
                $"but received {allRecords.Count}.");
        }

        return allRecords;
    }


    private static bool AreIdentical(
        InventoryRecord left,
        InventoryRecord right)
    {
        return left.Id == right.Id
            && string.Equals(left.Name, right.Name, StringComparison.Ordinal)
            && string.Equals(left.Category, right.Category, StringComparison.Ordinal)
            && left.Price == right.Price
            && left.Quantity == right.Quantity
            && left.LastUpdated == right.LastUpdated;
    }

    private static void ValidatePage(
        InventoryPageResponse? response,
        int requestedPage,
        int pageSize,
        int totalPages,
        int totalRecords)
    {
        if (response is null || response.Records is null)
            throw new InvalidDataException("Invalid page response.");

        if (totalPages < 1 || totalRecords < 0)
            throw new InvalidDataException("Invalid pagination metadata.");

        int expectedTotalPages = (int)Math.Max(
            1,
            ((long)totalRecords + pageSize - 1) / pageSize);

        if (totalPages != expectedTotalPages)
            throw new InvalidDataException(
                "Total pages do not match total records.");

        if (response.Page != requestedPage ||
            response.PageSize != pageSize ||
            response.TotalPages != totalPages ||
            response.TotalRecords != totalRecords)
        {
            throw new InvalidDataException(
                $"Inconsistent metadata on page {requestedPage}.");
        }

        // Record counts are validated after fetching all pages,
        // so verified adjacent-boundary overlaps can be handled.
    }
}
