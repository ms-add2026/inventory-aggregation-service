using System.Text.Json;
using Inventory.Models;

namespace Inventory.Clients;

public sealed class InventoryApiClient : IInventoryApiClient
{
    private readonly HttpClient _httpClient;

    public InventoryApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<InventoryPageResponse> GetPageAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page));

        if (pageSize is < 1 or > 25)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        var endpoint = $"api/records?page={page}&pageSize={pageSize}";

        using var response = await _httpClient.GetAsync(
            endpoint,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Inventory API returned HTTP {(int)response.StatusCode}",
                null,
                response.StatusCode);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        // Temp: view the raw upstream response.
        Console.WriteLine(json);

        var result = JsonSerializer.Deserialize<InventoryPageResponse>(
            json,
            JsonSerializerOptions.Web);

        return result ?? throw new JsonException(
            "Inventory API returned an empty or invalid response.");
    }
}