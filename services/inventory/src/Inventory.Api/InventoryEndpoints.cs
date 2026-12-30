using BuildingBlocks.Common;
using BuildingBlocks.Security;
using Inventory.Application;
using Inventory.Domain;
using MediatR;

namespace Inventory.Api;

public sealed record AdjustStockRequest(string? WarehouseId, int Delta, AdjustReason Reason, string? Note);

public sealed record ThresholdRequest(int Threshold);

public sealed record SyncRequest(int InitialOnHand = 0);

public static class InventoryEndpoints
{
    private const string Read = Permissions.PolicyPrefix + "inventory:read";
    private const string Write = Permissions.PolicyPrefix + "inventory:write";

    public static void MapInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        var shop = app.MapGroup("/api/v1/inventory").WithTags("Inventory");
        shop.MapGet("/availability", async (ISender s, CancellationToken ct, string? skus) =>
                Results.Ok(await s.Send(new AvailabilityQuery(Split(skus)), ct)))
            .WithName("GetAvailability")
            .WithSummary("Stock status of up to 100 SKUs (comma separated). The number is only given when 5 or fewer are left.")
            .Produces<IReadOnlyList<Availability>>().ProducesProblem(StatusCodes.Status400BadRequest)
            .AllowAnonymous();

        var admin = app.MapGroup("/api/v1/admin/inventory").WithTags("Inventory admin");

        admin.MapGet("/", async (ISender s, CancellationToken ct, string? search, string? status, int page = 1, int pageSize = 20) =>
                Results.Ok(await s.Send(new ListStockQuery(search, status == "low", page, pageSize), ct)))
            .WithName("ListStock").WithSummary("Stock per SKU and warehouse. status=low lists items under their threshold.")
            .Produces<PagedResult<StockRow>>().RequireAuthorization(Read);

        admin.MapGet("/movements", async (ISender s, CancellationToken ct, string? sku, DateTime? from, DateTime? to,
                int page = 1, int pageSize = 20) =>
                Results.Ok(await s.Send(new MovementsQuery(sku, from?.ToUniversalTime(), to?.ToUniversalTime(), page, pageSize), ct)))
            .WithName("ListStockMovements").WithSummary("The stock ledger, newest first.")
            .Produces<PagedResult<MovementRow>>().RequireAuthorization(Read);

        admin.MapGet("/{sku}", async (string sku, ISender s, CancellationToken ct) =>
                Results.Ok(await s.Send(new StockDetailQuery(sku), ct)))
            .WithName("GetStock").WithSummary("One SKU: stock per warehouse and its last 20 movements.")
            .Produces<StockDetail>().ProducesProblem(StatusCodes.Status404NotFound).RequireAuthorization(Read);

        admin.MapPost("/{sku}/adjust", async (string sku, AdjustStockRequest body, HttpContext ctx, ISender s, CancellationToken ct) =>
                Results.Ok(await s.Send(new AdjustStockCommand(
                    sku, body.WarehouseId ?? Warehouse.Main, body.Delta, body.Reason, body.Note, ctx.User.Actor()), ct)))
            .WithName("AdjustStock").WithSummary("Add or remove units, with a reason. on_hand never goes below reserved.")
            .Produces<StockRow>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization(Write);

        admin.MapPut("/{sku}/threshold", async (string sku, ThresholdRequest body, ISender s, CancellationToken ct) =>
                Results.Ok(await s.Send(new SetThresholdCommand(sku, body.Threshold), ct)))
            .WithName("SetLowStockThreshold").WithSummary("Below this available quantity the SKU counts as low.")
            .Produces<StockRow>().ProducesProblem(StatusCodes.Status404NotFound).RequireAuthorization(Write);

        admin.MapPost("/sync", async (SyncRequest body, HttpContext ctx, IWebHostEnvironment env, ISender s, CancellationToken ct) =>
                body.InitialOnHand != 0 && !env.IsDevelopment()
                    ? Problems.Build(ctx, 400, "INVENTORY_DEMO_STOCK_DISABLED", "initialOnHand is only allowed in development.")
                    : Results.Ok(await s.Send(new SyncCatalogCommand(body.InitialOnHand, ctx.User.Actor()), ct)))
            .WithName("SyncInventoryWithCatalog").WithSummary("Create missing stock rows for every published product.")
            .Produces<SyncResult>().RequireAuthorization(Write);
    }

    private static string[] Split(string? skus) =>
        skus?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
}
