using System.Diagnostics;
using System.Text.Json;
using BuildingBlocks.Common;
using Inventory.Application;
using Inventory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Infrastructure.Persistence;

internal sealed class StockRepository(InventoryDb db) : IStockRepository
{
    public Task<List<StockItem>> GetAsync(IReadOnlyCollection<string> skus, CancellationToken ct) =>
        db.StockItems.Where(i => skus.Contains(i.Sku)).ToListAsync(ct);

    public Task<PagedResult<StockItem>> ListAsync(StockFilter filter, CancellationToken ct)
    {
        var query = db.StockItems.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var text = filter.Search.Trim();
            query = query.Where(i => i.Sku.Contains(text) || i.ProductName.Contains(text));
        }

        if (filter.LowOnly) query = query.Where(i => i.OnHand - i.Reserved < i.LowStockThreshold);
        return PageAsync(query, query.OrderBy(i => i.Sku).ThenBy(i => i.WarehouseCode), filter.Page, filter.PageSize, ct);
    }

    public Task<PagedResult<StockMovement>> MovementsAsync(MovementFilter filter, CancellationToken ct)
    {
        var query = db.Movements.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(filter.Sku)) query = query.Where(m => m.Sku == filter.Sku);
        if (filter.From is { } from) query = query.Where(m => m.OccurredAt >= from);
        if (filter.To is { } to) query = query.Where(m => m.OccurredAt <= to);
        // GUID v7 ids are time ordered, which breaks ties between movements of the same instant.
        return PageAsync(query, query.OrderByDescending(m => m.OccurredAt).ThenByDescending(m => m.Id), filter.Page, filter.PageSize, ct);
    }

    public void Add(StockItem item) => db.StockItems.Add(item);

    public void Add(StockMovement movement) => db.Movements.Add(movement);

    private static async Task<PagedResult<T>> PageAsync<T>(IQueryable<T> all, IQueryable<T> ordered, int page, int size, CancellationToken ct) =>
        new(await ordered.Skip((page - 1) * size).Take(size).ToListAsync(ct), page, size, await all.LongCountAsync(ct));
}

internal sealed class EfOutbox(InventoryDb db, TimeProvider time) : IOutbox
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Add(IntegrationEvent e)
    {
        var activity = Activity.Current;
        db.Outbox.Add(new OutboxMessage
        {
            Id = Ids.NewGuidV7(),
            AggregateType = e.AggregateType,
            AggregateId = e.AggregateId,
            Topic = e.Topic,
            EventType = e.Type,
            Payload = JsonSerializer.Serialize(e.Data, Json),
            Headers = JsonSerializer.Serialize(new { source = "inventory", correlationId = activity?.TraceId.ToString(), traceparent = activity?.Id }, Json),
            OccurredAt = time.GetUtcNow().UtcDateTime,
        });
    }
}
