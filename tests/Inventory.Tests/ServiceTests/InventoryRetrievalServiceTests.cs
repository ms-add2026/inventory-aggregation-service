
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Inventory.Clients;
using Inventory.Models;
using Inventory.Services;
using Xunit;

namespace Inventory.Tests;

public class InventoryRetrievalServiceTests
{
    private const int PageSize = 25;

    // ============================================================
    // GROUP 1: HAPPY PATH & PAGINATION
    // ============================================================

    [Theory]
    [InlineData(10, 1)]  // Single page
    [InlineData(50, 2)]  // Exact multiple of page size
    [InlineData(57, 3)]  // Partial final page
    public async Task GetAllRecordsAsync_ValidPages_ReturnsAllRecords(
        int totalRecords,
        int totalPages)
    {
        // Arrange
        var pages = Enumerable.Range(1, totalPages)
            .ToDictionary(
                page => page,
                page => CreatePage(page, totalRecords, totalPages));

        var fakeClient = new FakeInventoryApiClient(pages);
        var service = new InventoryRetrievalService(fakeClient);

        // Act
        var records = await service.GetAllRecordsAsync();

        // Assert: All records were retrieved.
        Assert.Equal(totalRecords, records.Count);

        // Assert: IDs are unique and ordered correctly.
        var expectedIds = Enumerable.Range(1001, totalRecords);

        Assert.Equal(expectedIds, records.Select(r => r.Id));

        // Assert: Every page was fetched exactly once.
        Assert.Equal(
            Enumerable.Range(1, totalPages),
            fakeClient.RequestedPages.OrderBy(p => p));
    }

    // ============================================================
    // GROUP 2: DUPLICATE RECORDS & BOUNDARY OVERLAPS
    // ============================================================

    [Fact]
    public async Task GetAllRecordsAsync_IdenticalBoundaryOverlap_ReturnsUniqueRecords()
    {
        // Arrange: Two pages containing 50 unique records.
        var page1 = CreatePage(1, 50, 2);
        var page2 = CreatePage(2, 50, 2);

        // Simulate observed upstream behavior:
        // Page 2 contains 26 records because its first record
        // repeats the last record of page 1.
        page2.Records.Insert(0, CopyRecord(page1.Records[^1]));

        var service = CreateService(page1, page2);

        // Act
        var records = await service.GetAllRecordsAsync();

        // Assert: The boundary duplicate is ignored.
        Assert.Equal(50, records.Count);
        Assert.Equal(50, records.Select(r => r.Id).Distinct().Count());

        Assert.Equal(
            Enumerable.Range(1001, 50),
            records.Select(r => r.Id));
    }

    [Fact]
    public async Task GetAllRecordsAsync_ConflictingBoundaryOverlap_Throws()
    {
        // Arrange
        var page1 = CreatePage(1, 50, 2);
        var page2 = CreatePage(2, 50, 2);

        var duplicate = CopyRecord(page1.Records[^1]);

        // Same ID, different price: this is a data conflict.
        duplicate.Price += 5m;

        page2.Records.Insert(0, duplicate);

        var service = CreateService(page1, page2);

        // Assert: Conflicting data must never be silently discarded.
        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetAllRecordsAsync());
    }

    [Fact]
    public async Task GetAllRecordsAsync_DuplicateWithinPage_Throws()
    {
        // Arrange
        var page1 = CreatePage(1, 50, 2);
        var page2 = CreatePage(2, 50, 2);

        // Replace record 1028 with another copy of 1027.
        // The page still has 25 entries, but an ID is duplicated
        // and another record is missing.
        page2.Records[2] = CopyRecord(page2.Records[1]);

        var service = CreateService(page1, page2);

        // Assert: Duplicate IDs within a page are invalid.
        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetAllRecordsAsync());
    }

    [Fact]
    public async Task GetAllRecordsAsync_NonBoundaryDuplicate_Throws()
    {
        // Arrange
        var page1 = CreatePage(1, 50, 2);
        var page2 = CreatePage(2, 50, 2);

        // Repeat a record from the middle of page 1
        // in the middle of page 2.
        page2.Records[10] = CopyRecord(page1.Records[4]);

        var service = CreateService(page1, page2);

        // Assert: Only verified boundary duplicates are permitted.
        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetAllRecordsAsync());
    }


    // ============================================================
    // GROUP 3: INVALID PAGINATION & INCOMPLETE DATA
    // ============================================================

    // TEST 1: A page returns fewer records than expected.
    [Fact]
    public async Task GetAllRecordsAsync_MissingRecord_Throws()
    {
        // Arrange: Expected 50 records across two pages.
        var page1 = CreatePage(1, 50, 2);
        var page2 = CreatePage(2, 50, 2);

        // Simulate a missing record on page 2.
        page2.Records.RemoveAt(5);

        var service = CreateService(page1, page2);

        // Assert: Never return incomplete inventory as success.
        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetAllRecordsAsync());
    }

    // TEST 2: Pagination metadata changes between pages.
    [Fact]
    public async Task GetAllRecordsAsync_InconsistentMetadata_Throws()
    {
        // Arrange
        var page1 = CreatePage(1, 50, 2);
        var page2 = CreatePage(2, 50, 2);

        // Page 1 reports 50 total records.
        // Page 2 incorrectly reports 51.
        page2.TotalRecords = 51;

        var service = CreateService(page1, page2);

        // Assert: Metadata inconsistency must be detected.
        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetAllRecordsAsync());
    }

    // TEST 3: An unexpected extra record must not be accepted.
    [Fact]
    public async Task GetAllRecordsAsync_UnexpectedExtraRecord_Throws()
    {
        // Arrange
        var page1 = CreatePage(1, 50, 2);
        var page2 = CreatePage(2, 50, 2);

        // Add an extra unique record at the start of page 2.
        // This is NOT an identical boundary overlap.
        var extraRecord = CopyRecord(page2.Records[0]);
        extraRecord.Id = 9999;

        page2.Records.Insert(0, extraRecord);

        var service = CreateService(page1, page2);

        // Assert: Reject 26 records unless the extra record
        // is the verified boundary duplicate.
        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetAllRecordsAsync());
    }
    // ============================================================
    // SHARED TEST HELPERS
    // ============================================================

    private static InventoryRetrievalService CreateService(
        params InventoryPageResponse[] pages)
    {
        var pagesByNumber = pages.ToDictionary(
            page => page.Page,
            page => page);

        return new InventoryRetrievalService(
            new FakeInventoryApiClient(pagesByNumber));
    }

    // Generates a correctly paginated response.
    private static InventoryPageResponse CreatePage(
        int page,
        int totalRecords,
        int totalPages)
    {
        int offset = (page - 1) * PageSize;
        int count = Math.Min(PageSize, totalRecords - offset);

        var records = Enumerable.Range(1001 + offset, count)
            .Select(id => new InventoryRecord
            {
                Id = id,
                Name = $"Item {id}",
                Category = "Electronics",
                Price = 10.50m,
                Quantity = 3,
                LastUpdated = new DateTimeOffset(
                    2026, 9, 1, 0, 0, 0, TimeSpan.Zero)
            })
            .ToList();

        return new InventoryPageResponse
        {
            Records = records,
            Page = page,
            PageSize = PageSize,
            TotalPages = totalPages,
            TotalRecords = totalRecords
        };
    }

    // Creates an independent object with identical values.
    // This ensures tests compare record contents, not references.
    private static InventoryRecord CopyRecord(InventoryRecord source)
    {
        return new InventoryRecord
        {
            Id = source.Id,
            Name = source.Name,
            Category = source.Category,
            Price = source.Price,
            Quantity = source.Quantity,
            LastUpdated = source.LastUpdated
        };
    }

    // Fake API client: No network calls are made.
    private sealed class FakeInventoryApiClient : IInventoryApiClient
    {
        private readonly Dictionary<int, InventoryPageResponse> _pages;

        // Thread-safe because page retrieval can happen concurrently.
        public ConcurrentBag<int> RequestedPages { get; } = new();

        public FakeInventoryApiClient(
            Dictionary<int, InventoryPageResponse> pages)
        {
            _pages = pages;
        }

        public Task<InventoryPageResponse> GetPageAsync(
            int page,
            int pageSize,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(PageSize, pageSize);

            cancellationToken.ThrowIfCancellationRequested();

            RequestedPages.Add(page);

            return Task.FromResult(_pages[page]);
        }
    }
}
