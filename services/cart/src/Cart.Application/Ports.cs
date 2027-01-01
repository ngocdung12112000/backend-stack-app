using Cart.Domain;

namespace Cart.Application;

public sealed record CatalogSku(SkuSnapshot Item, bool Purchasable);

public sealed class CatalogUnavailableException(Exception inner) : Exception("Catalog is unavailable.", inner);

public interface ICatalogSkus
{
    /// <summary>Null when catalog has no such SKU.</summary>
    /// <exception cref="CatalogUnavailableException">Catalog did not answer.</exception>
    Task<CatalogSku?> FindAsync(string sku, CancellationToken ct);
}

public interface IStockSource
{
    /// <summary>Available quantity per SKU, or null when inventory did not answer (the cart keeps working).</summary>
    Task<IReadOnlyDictionary<string, int>?> TryCheckAsync(IReadOnlyCollection<string> skus, CancellationToken ct);
}

public interface ICartStore
{
    Task<ShoppingCart> GetAsync(string cartId, CancellationToken ct);

    /// <summary>
    /// Reads the cart, runs <paramref name="change"/> and saves the result atomically; runs it again if the cart was
    /// changed in the meantime. Nothing is saved when it returns false. Only a write of the buyer
    /// (<paramref name="byBuyer"/>) restarts the expiry.
    /// </summary>
    Task<ShoppingCart> UpdateAsync(string cartId, bool byBuyer, Func<ShoppingCart, bool> change, CancellationToken ct);

    /// <summary>Merges the guest cart into the user cart and deletes it, atomically (BR-04).</summary>
    Task<ShoppingCart> MergeAsync(string guestCartId, string userCartId, CancellationToken ct);

    Task ClearAsync(string cartId, CancellationToken ct);

    /// <summary>Carts that may hold this product (reverse index; can contain carts that no longer do).</summary>
    Task<IReadOnlyList<string>> CartsWithProductAsync(Guid productId, CancellationToken ct);

    /// <summary>Removes the cart from the index of the product if the cart no longer exists.</summary>
    Task ForgetIfGoneAsync(Guid productId, string cartId, CancellationToken ct);
}
