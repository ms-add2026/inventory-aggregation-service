
namespace Inventory.Models;

public sealed record MostRecentInventoryRecord(
    int Id,
    string Name,
    DateTimeOffset LastUpdated);

public sealed record CategoryInventorySummary(
    string Category,
    decimal TotalInventoryValue,
    int AvailableRecordCount,
    MostRecentInventoryRecord MostRecentlyUpdated,
    IReadOnlyList<InventoryRecord> Items);

public sealed record InventorySummaryResponse(
    IReadOnlyList<CategoryInventorySummary> Categories);
