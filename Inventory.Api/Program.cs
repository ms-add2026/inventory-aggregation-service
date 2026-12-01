using Inventory.Clients;
using System.Text.Json;  
using Inventory.Services;


var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

builder.Services.AddHttpClient<IInventoryApiClient, InventoryApiClient>(
    (serviceProvider, client) =>
    {
        var config = serviceProvider.GetRequiredService<IConfiguration>();

        client.BaseAddress = new Uri(
            config["InventoryApi:BaseUrl"]
            ?? throw new InvalidOperationException("Missing API base URL."));

        client.DefaultRequestHeaders.Add(
            "X-API-Key",
            config["InventoryApi:ApiKey"]
            ?? throw new InvalidOperationException("Missing API key."));
    });

builder.Services.AddScoped<InventoryRetrievalService>();

builder.Services.Configure<InventoryRetryOptions>(
    builder.Configuration.GetSection("InventoryRetry"));

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();



app.MapGet("/debug/inventory", async (
InventoryRetrievalService retrievalService,
CancellationToken cancellationToken) =>
{
    try
    {
        var records = await retrievalService.GetAllRecordsAsync(cancellationToken);

        return Results.Ok(new
        {
            TotalRecords = records.Count,
            Records = records
        });
    }
    catch (HttpRequestException)
    {
        return Results.Problem(
            "Unable to retrieve upstream inventory.",
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (JsonException)
    {
        return Results.Problem(
            "Invalid response from upstream inventory.",
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (InvalidDataException ex)
    {
        app.Logger.LogError(ex, "Inventory retrieval validation failed");

        return Results.Problem(
            "Upstream inventory data failed validation.",
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem(
            "Upstream inventory request timed out.",
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
});


app.Run();

