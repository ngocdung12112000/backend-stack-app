using Cart.Domain;

namespace Cart.Application;

public enum LineStatus { Ok, OutOfStock, Unavailable }

public sealed record CartLineView(
    string Sku, Guid ProductId, string Slug, string Name, string VariantLabel, string? ImageUrl,
    decimal UnitPrice, int Quantity, decimal LineTotal, LineStatus Status);

public sealed record CartView(
    IReadOnlyList<CartLineView> Lines, decimal Subtotal, string Currency, int ItemCount, IReadOnlyList<CartWarning> Warnings)
{
    public static CartView Of(ShoppingCart cart, IReadOnlyDictionary<string, int>? stock, IReadOnlyList<CartWarning> warnings) =>
        new([.. cart.Lines.Select(l => new CartLineView(
                l.Sku, l.ProductId, l.Slug, l.Name, l.VariantLabel, l.ImageUrl, l.UnitPrice, l.Quantity, l.UnitPrice * l.Quantity,
                l.Unavailable ? LineStatus.Unavailable : ShoppingCart.Buyable(l, stock) ? LineStatus.Ok : LineStatus.OutOfStock))],
            cart.Subtotal(stock), cart.Currency, cart.ItemCount, warnings);
}
