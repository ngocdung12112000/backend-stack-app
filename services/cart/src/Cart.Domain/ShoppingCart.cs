namespace Cart.Domain;

public sealed class CartException(string code, string message, int? available = null) : Exception(message)
{
    public const string LineLimit = "CART_LINE_LIMIT";
    public const string QuantityLimit = "CART_QUANTITY_LIMIT";
    public const string InsufficientStock = "CART_INSUFFICIENT_STOCK";
    public const string SkuUnavailable = "CART_SKU_UNAVAILABLE";
    public const string LineNotFound = "CART_LINE_NOT_FOUND";

    public string Code { get; } = code;

    /// <summary>Set with <see cref="InsufficientStock"/>.</summary>
    public int? Available { get; } = available;
}

/// <summary>A SKU as catalog sells it now.</summary>
public sealed record SkuSnapshot(
    string Sku, Guid ProductId, string Slug, string Name, string VariantLabel, string? ImageUrl, decimal Price, string Currency, long Version);

public sealed record VariantChange(decimal Price, bool Purchasable);

/// <summary>A newer state of a product. A SKU that is missing from <see cref="Variants"/> is no longer sold.</summary>
public sealed record ProductChange(
    Guid ProductId, long Version, string Name, string Slug, string? ImageUrl, IReadOnlyDictionary<string, VariantChange> Variants);

public sealed class CartLine
{
    public string Sku { get; set; } = string.Empty;
    public Guid ProductId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string VariantLabel { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public decimal UnitPrice { get; set; }
    /// <summary>The price the buyer last saw.</summary>
    public decimal PriceAtAdd { get; set; }
    public int Quantity { get; set; }
    public DateTime AddedAt { get; set; }
    public long Version { get; set; }
    public bool Unavailable { get; set; }
}

public sealed record CartWarning(string Code, string Sku, decimal? OldPrice = null, decimal? NewPrice = null, int? Quantity = null)
{
    public const string PriceChanged = "PRICE_CHANGED";
    public const string OutOfStock = "OUT_OF_STOCK";
    public const string QuantityReduced = "QUANTITY_REDUCED";
    public const string Unavailable = "UNAVAILABLE";
    public const string StockUnchecked = "STOCK_UNCHECKED";
}

public sealed record CartCheck(IReadOnlyList<CartWarning> Warnings, bool Changed);

/// <summary>The lines of one cart and the F06 business rules.</summary>
public sealed class ShoppingCart
{
    public const int MaxLines = 50;
    public const int MaxQuantity = 10;

    private readonly Dictionary<string, CartLine> _lines = new(StringComparer.Ordinal);

    public ShoppingCart(IEnumerable<CartLine>? lines = null, string currency = "USD")
    {
        foreach (var line in lines ?? []) _lines[line.Sku] = line;
        Currency = currency;
    }

    public string Currency { get; private set; }
    public IReadOnlyList<CartLine> Lines => [.. _lines.Values.OrderBy(l => l.AddedAt).ThenBy(l => l.Sku, StringComparer.Ordinal)];
    public int ItemCount => _lines.Values.Sum(l => l.Quantity);
    public int QuantityOf(string sku) => _lines.TryGetValue(sku, out var line) ? line.Quantity : 0;

    /// <param name="available">Stock of the SKU, or null when inventory could not be asked.</param>
    public void Add(SkuSnapshot item, int quantity, int? available, DateTime now)
    {
        var line = _lines.GetValueOrDefault(item.Sku);
        if (line is null && _lines.Count >= MaxLines)
            throw new CartException(CartException.LineLimit, $"A cart holds at most {MaxLines} different items.");

        var total = (line?.Quantity ?? 0) + quantity;
        EnsureQuantity(total, available);

        line ??= _lines[item.Sku] = new CartLine { Sku = item.Sku, AddedAt = now, PriceAtAdd = item.Price };
        line.ProductId = item.ProductId;
        line.Slug = item.Slug;
        line.Name = item.Name;
        line.VariantLabel = item.VariantLabel;
        line.ImageUrl = item.ImageUrl;
        line.UnitPrice = item.Price;
        line.Version = item.Version;
        line.Unavailable = false;
        line.Quantity = total;
        Currency = item.Currency;
    }

    /// <summary>0 removes the line. Only an increase is checked against the stock.</summary>
    public void SetQuantity(string sku, int quantity, int? available)
    {
        if (!_lines.TryGetValue(sku, out var line))
            throw new CartException(CartException.LineNotFound, "This item is not in the cart.");
        if (quantity == 0)
        {
            _lines.Remove(sku);
            return;
        }

        EnsureQuantity(quantity, quantity > line.Quantity ? available : null);
        line.Quantity = quantity;
    }

    public bool Remove(string sku) => _lines.Remove(sku);

    /// <summary>BR-04: same SKU keeps the larger quantity; new SKUs are added, oldest first, while there is room.</summary>
    public void MergeFrom(ShoppingCart guest)
    {
        if (_lines.Count == 0) Currency = guest.Currency;
        foreach (var line in guest.Lines)
        {
            if (_lines.TryGetValue(line.Sku, out var own)) own.Quantity = Math.Max(own.Quantity, line.Quantity);
            else if (_lines.Count < MaxLines) _lines[line.Sku] = line;
        }
    }

    /// <summary>Applies a newer product state. Events can arrive again or out of order, so older ones are ignored.</summary>
    public bool Apply(ProductChange change)
    {
        var changed = false;
        foreach (var line in _lines.Values.Where(l => l.ProductId == change.ProductId && l.Version < change.Version))
        {
            line.Version = change.Version;
            line.Name = change.Name;
            line.Slug = change.Slug;
            line.ImageUrl = change.ImageUrl;
            var variant = change.Variants.GetValueOrDefault(line.Sku);
            line.Unavailable = variant is not { Purchasable: true };
            if (variant is not null) line.UnitPrice = variant.Price;
            changed = true;
        }

        return changed;
    }

    public bool MarkDeleted(Guid productId, long version)
    {
        var changed = false;
        foreach (var line in _lines.Values.Where(l => l.ProductId == productId && l.Version < version))
        {
            line.Version = version;
            line.Unavailable = true;
            changed = true;
        }

        return changed;
    }

    /// <summary>BR-06. Lowers quantities to the stock; <paramref name="acknowledge"/> marks price changes as seen.</summary>
    public CartCheck Check(IReadOnlyDictionary<string, int>? stock, bool acknowledge)
    {
        var warnings = new List<CartWarning>();
        var changed = false;
        foreach (var line in Lines)
        {
            if (line.Unavailable)
            {
                warnings.Add(new(CartWarning.Unavailable, line.Sku));
                continue;
            }

            if (stock is not null && stock.TryGetValue(line.Sku, out var available))
            {
                if (available <= 0)
                {
                    warnings.Add(new(CartWarning.OutOfStock, line.Sku));
                }
                else if (line.Quantity > available)
                {
                    line.Quantity = available;
                    changed = true;
                    warnings.Add(new(CartWarning.QuantityReduced, line.Sku, Quantity: available));
                }
            }

            if (line.UnitPrice == line.PriceAtAdd) continue;

            warnings.Add(new(CartWarning.PriceChanged, line.Sku, OldPrice: line.PriceAtAdd, NewPrice: line.UnitPrice));
            if (!acknowledge) continue;
            line.PriceAtAdd = line.UnitPrice;
            changed = true;
        }

        return new CartCheck(warnings, changed);
    }

    public decimal Subtotal(IReadOnlyDictionary<string, int>? stock) =>
        _lines.Values.Where(l => Buyable(l, stock)).Sum(l => l.UnitPrice * l.Quantity);

    public static bool Buyable(CartLine line, IReadOnlyDictionary<string, int>? stock) =>
        !line.Unavailable && !(stock is not null && stock.TryGetValue(line.Sku, out var available) && available <= 0);

    private static void EnsureQuantity(int quantity, int? available)
    {
        if (quantity > MaxQuantity)
            throw new CartException(CartException.QuantityLimit, $"At most {MaxQuantity} of one item.");
        if (quantity > available)
            throw new CartException(CartException.InsufficientStock, $"Only {available} left in stock.", available);
    }
}
