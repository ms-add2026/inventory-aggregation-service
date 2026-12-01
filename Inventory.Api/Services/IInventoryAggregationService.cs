
using Inventory.Models;

namespace Inventory.Services;

public interface IInventoryAggregationService
{
    InventorySummaryResponse Aggregate(
        IReadOnlyList<InventoryRecord> records);
}
