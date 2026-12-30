using BuildingBlocks.Common;
using Inventory.Domain;

namespace Inventory.Application;

/// <summary>Another writer changed the row first. Reload and try again.</summary>
public sealed class ConcurrentUpdateException(Exception? inner = null) : Exception("The stock was changed by another request.", inner);

public sealed record StockFilter(string? Search, bool LowOnly, int Page, int PageSize);

public sealed record MovementFilter(string? Sku, DateTime? From, DateTime? To, int Page, int PageSize);

public interface IStockRepository
{
    Task<List<StockItem>> GetAsync(IReadOnlyCollection<string> skus, CancellationToken ct);
    Task<PagedResult<StockItem>> ListAsync(StockFilter filter, CancellationToken ct);
    Task<PagedResult<StockMovement>> MovementsAsync(MovementFilter filter, CancellationToken ct);
    void Add(StockItem item);
    void Add(StockMovement movement);
}

public interface IUnitOfWork
{
    /// <exception cref="ConcurrentUpdateException">A row changed (or was inserted) since it was read.</exception>
    Task SaveChangesAsync(CancellationToken ct);

    /// <summary>Forgets everything read, so the next read sees the database again.</summary>
    void Reset();
}

public interface IOutbox
{
    void Add(IntegrationEvent e);
}

/// <summary>Short-lived copy of the public availability answers (spec: 5 seconds). Must never fail a request.</summary>
public interface IAvailabilityCache
{
    Task<IReadOnlyDictionary<string, int>> GetAsync(IReadOnlyCollection<string> skus, CancellationToken ct);
    Task SetAsync(IReadOnlyDictionary<string, int> available, CancellationToken ct);
}

public sealed record CatalogVariant(string? Sku);

public sealed record CatalogProduct(Guid ProductId, string? Name, IReadOnlyList<CatalogVariant>? Variants);

public sealed record CatalogPage(IReadOnlyList<CatalogProduct> Items, Guid? Next);

/// <summary>Catalog's internal export of published products.</summary>
public interface ICatalogSource
{
    Task<CatalogPage> GetPageAsync(Guid? after, CancellationToken ct);
}
