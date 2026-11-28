using Inventory.Models;

namespace Inventory.Clients;

public interface IInventoryApiClient
{
    Task<InventoryPageResponse> GetPageAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);
}