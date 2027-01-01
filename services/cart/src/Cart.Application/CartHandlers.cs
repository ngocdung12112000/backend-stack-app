using Cart.Domain;
using FluentValidation;
using MediatR;

namespace Cart.Application;

public sealed record GetCartQuery(string CartId, bool Acknowledge) : IRequest<CartView>;
public sealed record AddItemCommand(string CartId, string Sku, int Quantity) : IRequest<CartView>;
public sealed record SetQuantityCommand(string CartId, string Sku, int Quantity) : IRequest<CartView>;
public sealed record RemoveItemCommand(string CartId, string Sku) : IRequest<CartView>;
public sealed record ClearCartCommand(string CartId) : IRequest;
public sealed record MergeCartsCommand(string UserCartId, string GuestCartId) : IRequest<CartView>;
public sealed record ApplyProductCommand(ProductChange Change) : IRequest;
public sealed record ProductDeletedCommand(Guid ProductId, long Version) : IRequest;

// The upper bounds only keep the arithmetic safe; the business limit (10) is a domain rule with its own error code.
public sealed class AddItemValidator : AbstractValidator<AddItemCommand>
{
    public AddItemValidator()
    {
        RuleFor(c => c.Sku).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Quantity).InclusiveBetween(1, 1000);
    }
}

public sealed class SetQuantityValidator : AbstractValidator<SetQuantityCommand>
{
    public SetQuantityValidator()
    {
        RuleFor(c => c.Sku).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Quantity).InclusiveBetween(0, 1000);
    }
}

public sealed class CartHandlers(ICartStore store, ICatalogSkus catalog, IStockSource stockSource, TimeProvider time) :
    IRequestHandler<GetCartQuery, CartView>,
    IRequestHandler<AddItemCommand, CartView>,
    IRequestHandler<SetQuantityCommand, CartView>,
    IRequestHandler<RemoveItemCommand, CartView>,
    IRequestHandler<ClearCartCommand>,
    IRequestHandler<MergeCartsCommand, CartView>,
    IRequestHandler<ApplyProductCommand>,
    IRequestHandler<ProductDeletedCommand>
{
    public async Task<CartView> Handle(GetCartQuery query, CancellationToken ct)
    {
        var cart = await store.GetAsync(query.CartId, ct);
        if (cart.Lines.Count == 0) return CartView.Of(cart, null, []);

        var stock = await stockSource.TryCheckAsync([.. cart.Lines.Select(l => l.Sku)], ct);
        var check = cart.Check(stock, query.Acknowledge);
        if (check.Changed)
        {
            // Run the same check on the stored cart: it may have changed since it was read.
            cart = await store.UpdateAsync(query.CartId, byBuyer: false, c =>
            {
                check = c.Check(stock, query.Acknowledge);
                return check.Changed;
            }, ct);
        }

        return CartView.Of(cart, stock, check.Warnings);
    }

    public async Task<CartView> Handle(AddItemCommand command, CancellationToken ct)
    {
        var found = await catalog.FindAsync(command.Sku, ct);
        if (found is not { Purchasable: true })
            throw new CartException(CartException.SkuUnavailable, "This item cannot be bought.");

        var stock = await stockSource.TryCheckAsync([command.Sku], ct);
        int? available = stock is null ? null : stock.GetValueOrDefault(command.Sku);
        var cart = await store.UpdateAsync(command.CartId, byBuyer: true, c =>
        {
            c.Add(found.Item, command.Quantity, available, time.GetUtcNow().UtcDateTime);
            return true;
        }, ct);

        CartMetrics.Operation("add");
        return CartView.Of(cart, stock, stock is null ? [new(CartWarning.StockUnchecked, command.Sku)] : []);
    }

    public async Task<CartView> Handle(SetQuantityCommand command, CancellationToken ct)
    {
        var stock = command.Quantity > 0 ? await stockSource.TryCheckAsync([command.Sku], ct) : null;
        int? available = stock is null ? null : stock.GetValueOrDefault(command.Sku);
        var cart = await store.UpdateAsync(command.CartId, byBuyer: true, c =>
        {
            c.SetQuantity(command.Sku, command.Quantity, available);
            return true;
        }, ct);

        CartMetrics.Operation(command.Quantity == 0 ? "remove" : "update");
        return CartView.Of(cart, stock, []);
    }

    public async Task<CartView> Handle(RemoveItemCommand command, CancellationToken ct)
    {
        var cart = await store.UpdateAsync(command.CartId, byBuyer: true, c => c.Remove(command.Sku), ct);
        CartMetrics.Operation("remove");
        return CartView.Of(cart, null, []);
    }

    public async Task Handle(ClearCartCommand command, CancellationToken ct)
    {
        await store.ClearAsync(command.CartId, ct);
        CartMetrics.Operation("clear");
    }

    public async Task<CartView> Handle(MergeCartsCommand command, CancellationToken ct)
    {
        var cart = await store.MergeAsync(command.GuestCartId, command.UserCartId, ct);
        CartMetrics.Operation("merge");
        return CartView.Of(cart, null, []);
    }

    public Task Handle(ApplyProductCommand command, CancellationToken ct) =>
        ForEachCartAsync(command.Change.ProductId, cart => cart.Apply(command.Change), ct);

    public Task Handle(ProductDeletedCommand command, CancellationToken ct) =>
        ForEachCartAsync(command.ProductId, cart => cart.MarkDeleted(command.ProductId, command.Version), ct);

    private async Task ForEachCartAsync(Guid productId, Func<ShoppingCart, bool> change, CancellationToken ct)
    {
        foreach (var cartId in await store.CartsWithProductAsync(productId, ct))
        {
            var cart = await store.UpdateAsync(cartId, byBuyer: false, change, ct);
            if (cart.Lines.Count == 0) await store.ForgetIfGoneAsync(productId, cartId, ct);
        }
    }
}
