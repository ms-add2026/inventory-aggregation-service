
namespace Inventory.Clients;

public sealed class InventoryRetryOptions
{
    public int MaxRetries { get; set; } = 3;
    public int BaseDelayMs { get; set; } = 500;
    public int MaxFallbackDelayMs { get; set; } = 5000;
    public int MaxTotalRetryWaitMs { get; set; } = 20000;
}
