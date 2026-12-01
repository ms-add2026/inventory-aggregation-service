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

builder.Services.AddScoped(sp =>
    new InventoryRetrievalService(
        sp.GetRequiredService<IInventoryApiClient>(),
        builder.Configuration.GetValue<int>("InventoryRetrieval:MaxConcurrentRequests", 4)));

builder.Services.AddScoped<IInventoryAggregationService, InventoryAggregationService>();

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

app.MapGet("/api/inventory/summary", async Task<IResult> (
    InventoryRetrievalService retrievalService,
    IInventoryAggregationService aggregationService,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    try
    {
        // Retrieve and validate the entire upstream dataset.
        var records = await retrievalService.GetAllRecordsAsync(
            cancellationToken);

        logger.LogInformation(
            "Retrieved {RecordCount} unique inventory records.",
            records.Count);

        // Aggregate only after complete retrieval succeeds.
        var summary = aggregationService.Aggregate(records);

        return Results.Ok(summary);
    }
    catch (InvalidDataException ex)
    {
        logger.LogError(ex,
            "Invalid inventory data received from upstream API.");

        return Results.Problem(
            title: "Invalid upstream inventory data",
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (HttpRequestException ex)
    {
        logger.LogError(ex,
            "Failed to retrieve inventory from upstream API.");

        return Results.Problem(
            title: "Upstream inventory service unavailable",
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (JsonException ex)
    {
        logger.LogError(ex, "Invalid JSON received from upstream API.");

        return Results.Problem(
            title: "Malformed upstream inventory response",
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
    {
        logger.LogError(ex, "Upstream inventory request timed out.");

        return Results.Problem(
            title: "Upstream inventory request timed out",
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
})
.WithName("GetInventorySummary");


app.Run();

public partial class Program { }
