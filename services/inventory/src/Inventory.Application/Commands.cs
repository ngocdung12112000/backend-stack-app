using FluentValidation;
using Inventory.Domain;
using MediatR;

namespace Inventory.Application;

public sealed record StockRow(
    string Sku, Guid ProductId, string ProductName, string WarehouseId, int OnHand, int Reserved, int Available, int LowStockThreshold,
    bool IsLow)
{
    public static StockRow From(StockItem i) =>
        new(i.Sku, i.ProductId, i.ProductName, i.WarehouseCode, i.OnHand, i.Reserved, i.Available, i.LowStockThreshold, i.IsLow);
}

public sealed record AdjustStockCommand(string Sku, string WarehouseId, int Delta, AdjustReason Reason, string? Note, Actor Actor)
    : IRequest<StockRow>;

public sealed record SetThresholdCommand(string Sku, int Threshold) : IRequest<StockRow>;

/// <summary>A product was created or changed in catalog: every SKU needs a stock row (on hand 0).</summary>
public sealed record EnsureSkusCommand(CatalogProduct Product) : IRequest<int>;

/// <summary>Reads every published product from catalog. <see cref="InitialOnHand"/> stocks new SKUs (demo data, dev only).</summary>
public sealed record SyncCatalogCommand(int InitialOnHand, Actor Actor) : IRequest<SyncResult>;

public sealed record SyncResult(int Products, int CreatedSkus);

public sealed class AdjustStockValidator : AbstractValidator<AdjustStockCommand>
{
    public AdjustStockValidator()
    {
        RuleFor(c => c.Delta).NotEqual(0).InclusiveBetween(-1_000_000, 1_000_000);
        RuleFor(c => c.Reason).IsInEnum();
        RuleFor(c => c.Note).MaximumLength(500);
    }
}

public sealed class SetThresholdValidator : AbstractValidator<SetThresholdCommand>
{
    public SetThresholdValidator() => RuleFor(c => c.Threshold).InclusiveBetween(0, 1_000_000);
}

public sealed class SyncCatalogValidator : AbstractValidator<SyncCatalogCommand>
{
    public SyncCatalogValidator() => RuleFor(c => c.InitialOnHand).InclusiveBetween(0, 1_000);
}

internal static class StockWrites
{
    private const int Attempts = 5;

    /// <summary>Runs a read-change-save again when another writer got there first, so no change is lost.</summary>
    public static async Task<T> RetryOnConflictAsync<T>(this IUnitOfWork uow, Func<Task<T>> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work();
            }
            catch (ConcurrentUpdateException) when (attempt < Attempts)
            {
                uow.Reset();
                await Task.Delay(Random.Shared.Next(5, 30 * attempt));
            }
        }
    }

    public static StockException NotFound(string sku) => new(StockException.SkuNotFound, $"There is no stock record for {sku}.");

    public static void Publish(this IOutbox outbox, StockItem item, bool availableChanged, bool becameLow)
    {
        if (availableChanged)
            outbox.Add(new StockChangedV1(item.Sku, item.ProductId, item.Available, item.OnHand, item.WarehouseCode));
        if (becameLow) outbox.Add(new LowStockV1(item.Sku, item.ProductId, item.Available, item.LowStockThreshold));
    }

    public static void Apply(this StockItem item, int delta, AdjustReason reason, string? note, Actor actor, DateTime now,
        IStockRepository stock, IOutbox outbox)
    {
        var change = item.Adjust(delta, reason, note, actor, now);
        stock.Add(change.Movement); // the ledger row, the new quantity and the event are saved together (BR-07)
        outbox.Publish(item, change.AvailableChanged, change.BecameLow);
    }
}

public sealed class AdjustStockHandler(IStockRepository stock, IOutbox outbox, IUnitOfWork uow, TimeProvider time)
    : IRequestHandler<AdjustStockCommand, StockRow>
{
    public Task<StockRow> Handle(AdjustStockCommand c, CancellationToken ct) => uow.RetryOnConflictAsync(async () =>
    {
        var item = (await stock.GetAsync([c.Sku], ct)).FirstOrDefault(i => i.WarehouseCode == c.WarehouseId)
            ?? throw StockWrites.NotFound(c.Sku);
        item.Apply(c.Delta, c.Reason, c.Note, c.Actor, time.GetUtcNow().UtcDateTime, stock, outbox);
        await uow.SaveChangesAsync(ct);
        return StockRow.From(item);
    });
}

public sealed class SetThresholdHandler(IStockRepository stock, IOutbox outbox, IUnitOfWork uow)
    : IRequestHandler<SetThresholdCommand, StockRow>
{
    public Task<StockRow> Handle(SetThresholdCommand c, CancellationToken ct) => uow.RetryOnConflictAsync(async () =>
    {
        var items = await stock.GetAsync([c.Sku], ct);
        if (items.Count == 0) throw StockWrites.NotFound(c.Sku);
        foreach (var item in items)
            outbox.Publish(item, availableChanged: false, item.SetThreshold(c.Threshold));
        await uow.SaveChangesAsync(ct);
        return StockRow.From(items[0]);
    });
}

public sealed class EnsureSkusHandler(IStockRepository stock, IUnitOfWork uow) : IRequestHandler<EnsureSkusCommand, int>
{
    public async Task<int> Handle(EnsureSkusCommand c, CancellationToken ct)
    {
        var (created, _) = await CatalogSkus.EnsureAsync(c.Product, stock, ct);
        await uow.SaveChangesAsync(ct);
        return created.Count;
    }
}

internal static class CatalogSkus
{
    /// <summary>Adds the missing rows of one product to the unit of work and keeps the copied name up to date.</summary>
    public static async Task<(List<StockItem> Created, int Known)> EnsureAsync(
        CatalogProduct product, IStockRepository stock, CancellationToken ct)
    {
        var skus = (product.Variants ?? []).Select(v => v.Sku).OfType<string>().Where(s => s.Length is > 0 and <= 64).Distinct().ToList();
        if (skus.Count == 0) return ([], 0);

        var existing = await stock.GetAsync(skus, ct);
        foreach (var item in existing) item.Describe(product.ProductId, product.Name ?? item.ProductName);

        var created = skus.Except(existing.Select(i => i.Sku), StringComparer.OrdinalIgnoreCase)
            .Select(sku => StockItem.Create(sku, product.ProductId, product.Name ?? sku, Warehouse.Main))
            .ToList();
        created.ForEach(stock.Add);
        return (created, existing.Count);
    }
}

public sealed class SyncCatalogHandler(ICatalogSource catalog, IStockRepository stock, IOutbox outbox, IUnitOfWork uow, TimeProvider time)
    : IRequestHandler<SyncCatalogCommand, SyncResult>
{
    public async Task<SyncResult> Handle(SyncCatalogCommand c, CancellationToken ct)
    {
        var products = 0;
        var createdSkus = 0;
        Guid? after = null;
        do
        {
            var page = await catalog.GetPageAsync(after, ct);
            foreach (var product in page.Items)
            {
                createdSkus += await uow.RetryOnConflictAsync(async () =>
                {
                    var (created, _) = await CatalogSkus.EnsureAsync(product, stock, ct);
                    if (c.InitialOnHand > 0)
                        foreach (var item in created)
                            item.Apply(c.InitialOnHand, AdjustReason.Initial, "catalog sync", c.Actor, time.GetUtcNow().UtcDateTime,
                                stock, outbox);
                    await uow.SaveChangesAsync(ct);
                    return created.Count;
                });
                uow.Reset();
                products++;
            }

            after = page.Next;
        }
        while (after is not null);

        return new SyncResult(products, createdSkus);
    }
}
