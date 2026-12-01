
using Inventory.Models;
using Inventory.Services;
using Xunit;

namespace Inventory.Tests;

public class InventoryAggregationServiceTests
{
    private readonly InventoryAggregationService _service = new();

    [Fact]
    public void Aggregate_NormalizesCategoriesAndCalculatesValues()
    {
        var records = new[]
        {
            Record(1, " Electronics ", 10.50m, 2, 1),
            Record(2, "ELECTRONICS", 4.00m, 3, 3),

            // Zero quantity: excluded from every metric,
            // even though it has the newest timestamp.
            Record(3, "electronics", 999m, 0, 5),

            Record(4, " Toys ", 5m, 1, 2)
        };

        var result = _service.Aggregate(records);

        Assert.Equal(2, result.Categories.Count);

        var electronics = Assert.Single(
            result.Categories,
            c => c.Category == "Electronics");

        Assert.Equal(33.00m, electronics.TotalInventoryValue);
        Assert.Equal(2, electronics.AvailableRecordCount);
        Assert.Equal(2, electronics.MostRecentlyUpdated.Id);
        Assert.Equal(
            new[] { 1, 2 },
            electronics.Items.Select(r => r.Id));

        var toys = Assert.Single(
            result.Categories,
            c => c.Category == "Toys");

        Assert.Equal(5m, toys.TotalInventoryValue);
        Assert.Equal(1, toys.AvailableRecordCount);
    }

    [Fact]
    public void Aggregate_AllRecordsOutOfStock_ReturnsEmptyCategories()
    {
        var records = new[]
        {
            Record(1, "Electronics", 100m, 0, 1),
            Record(2, "Toys", 50m, 0, 2)
        };

        var result = _service.Aggregate(records);

        Assert.Empty(result.Categories);
    }

    [Fact]
    public void Aggregate_EqualUpdateTimes_UsesLowestIdAsTieBreaker()
    {
        var records = new[]
        {
            Record(20, "Electronics", 10m, 1, 3),
            Record(10, "Electronics", 20m, 1, 3)
        };

        var result = _service.Aggregate(records);

        var category = Assert.Single(result.Categories);

        Assert.Equal(10, category.MostRecentlyUpdated.Id);
        Assert.Equal(
            new[] { 10, 20 },
            category.Items.Select(r => r.Id));
    }

    private static InventoryRecord Record(
        int id,
        string category,
        decimal price,
        int quantity,
        int day)
    {
        return new InventoryRecord
        {
            Id = id,
            Name = $"Item {id}",
            Category = category,
            Price = price,
            Quantity = quantity,
            LastUpdated = new DateTimeOffset(
                2026, 9, day, 0, 0, 0, TimeSpan.Zero)
        };
    }
}
