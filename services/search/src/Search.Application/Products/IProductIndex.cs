using Search.Domain;

namespace Search.Application.Products;

public enum IndexWriteResult
{
    Applied,

    /// <summary>The index already holds this or a newer version, so nothing changed.</summary>
    Stale,
}

/// <summary>
/// Writes to the product index. Every write carries the product version and only wins over a strictly older one, so duplicates,
/// replays and out-of-order deliveries are harmless.
/// </summary>
public interface IProductIndex
{
    Task<IndexWriteResult> UpsertAsync(ProductDocument document, long version, CancellationToken ct);

    /// <summary>Also succeeds when there is no document: the version is still remembered for a while against older upserts.</summary>
    Task<IndexWriteResult> DeleteAsync(Guid productId, long version, CancellationToken ct);

    /// <summary>
    /// Sets <c>inStock</c> of an indexed product without changing its version. Does nothing for a product that is not indexed.
    /// <paramref name="inStock"/> gets the product's SKUs.
    /// </summary>
    Task RefreshStockAsync(Guid productId, Func<IReadOnlyCollection<string>, Task<bool>> inStock, CancellationToken ct);
}
