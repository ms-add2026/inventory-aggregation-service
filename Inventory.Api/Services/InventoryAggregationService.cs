
using System.Globalization;
using Inventory.Models;

namespace Inventory.Services;

public sealed class InventoryAggregationService
    : IInventoryAggregationService
{
    public InventorySummaryResponse Aggregate(
        IReadOnlyList<InventoryRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var categories = records
            // Out-of-stock records must not affect any metric.
            .Where(r => r.Quantity != 0)

            // Merge category names with inconsistent casing or spacing.
            .GroupBy(
                r => r.Category.Trim(),
                StringComparer.OrdinalIgnoreCase)

            .Select(group =>
            {
                // Deterministic item order.
                var items = group
                    .OrderBy(r => r.Id)
                    .ToArray();

                // Tie-break on ID when timestamps are equal.
                var latest = items
                    .OrderByDescending(r => r.LastUpdated)
                    .ThenBy(r => r.Id)
                    .First();

                var categoryName = CultureInfo.InvariantCulture
                    .TextInfo.ToTitleCase(
                        group.Key.ToLowerInvariant());

                return new CategoryInventorySummary(
                    Category: categoryName,
                    TotalInventoryValue: items.Sum(
                        r => r.Price * r.Quantity),
                    AvailableRecordCount: items.Length,
                    MostRecentlyUpdated: new MostRecentInventoryRecord(
                        latest.Id,
                        latest.Name,
                        latest.LastUpdated),
                    Items: items);
            })
            .OrderBy(c => c.Category, StringComparer.Ordinal)
            .ToArray();

        return new InventorySummaryResponse(categories);
    }
}
