using System.Text.RegularExpressions;
using Cart.Application;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Cart.Api;

public sealed record AddItemRequest(string Sku, int Quantity);
public sealed record QuantityRequest(int Quantity);
public sealed record MergeRequest(string GuestCartId);

/// <summary>Who the request's cart belongs to.</summary>
public static partial class CartOwner
{
    public const string Header = "X-Cart-Id";

    // A guest cart id is a ULID. Nothing else is accepted, so a header can never name a user's cart.
    [GeneratedRegex("^[0-9A-HJKMNP-TV-Z]{26}$")]
    private static partial Regex Ulid();

    public static bool IsGuestId(string? id) => id is not null && Ulid().IsMatch(id);

    public static string UserCartId(HttpContext ctx) =>
        Guid.TryParse(ctx.User.FindFirst("sub")?.Value, out var id)
            ? $"u-{id:N}"
            : throw new InvalidOperationException("Missing sub claim.");

    /// <summary>The cart id, or the problem to answer with. Null id and no problem: an anonymous request without a cart.</summary>
    public static (string? Id, IResult? Problem) Resolve(HttpContext ctx, bool required)
    {
        if (ctx.User.Identity?.IsAuthenticated == true) return (UserCartId(ctx), null);

        // A token that was sent but not accepted must not quietly turn into the guest cart.
        if (ctx.Request.Headers.Authorization.Count > 0)
            return (null, Problems.Build(ctx, 401, "CART_UNAUTHORIZED", "The access token is not valid."));

        var header = ctx.Request.Headers[Header].ToString();
        if (header.Length == 0)
            return (null, required ? Problems.Build(ctx, 400, "CART_ID_REQUIRED", $"Send the {Header} header.") : null);
        return IsGuestId(header)
            ? (header, null)
            : (null, Problems.Build(ctx, 400, "CART_ID_INVALID", $"{Header} must be a ULID."));
    }
}

public static class CartEndpoints
{
    public static void MapCartEndpoints(this WebApplication app)
    {
        var carts = app.MapGroup("/api/v1/carts").WithTags("Cart");

        carts.MapGet("/current", async (HttpContext ctx, ISender s, CancellationToken ct, bool acknowledge = false) =>
            {
                var (id, problem) = CartOwner.Resolve(ctx, required: false);
                if (problem is not null) return problem;
                return Results.Ok(id is null
                    ? new CartView([], 0, "USD", 0, [])
                    : await s.Send(new GetCartQuery(id, acknowledge), ct));
            })
            .WithName("GetCart").WithSummary("The cart of the token, or of X-Cart-Id. acknowledge=true marks price changes as seen.")
            .Produces<CartView>();

        carts.MapPost("/current/items", (AddItemRequest body, HttpContext ctx, ISender s, CancellationToken ct) =>
                Run(ctx, id => s.Send(new AddItemCommand(id, body.Sku, body.Quantity), ct)))
            .WithName("AddCartItem").WithSummary("Add a SKU; an existing line grows.")
            .Produces<CartView>().ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        carts.MapPatch("/current/items/{sku}", (string sku, QuantityRequest body, HttpContext ctx, ISender s, CancellationToken ct) =>
                Run(ctx, id => s.Send(new SetQuantityCommand(id, sku, body.Quantity), ct)))
            .WithName("SetCartItemQuantity").WithSummary("Set the quantity of a line; 0 removes it.")
            .Produces<CartView>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        carts.MapDelete("/current/items/{sku}", (string sku, HttpContext ctx, ISender s, CancellationToken ct) =>
                Run(ctx, id => s.Send(new RemoveItemCommand(id, sku), ct)))
            .WithName("RemoveCartItem").WithSummary("Remove a line.").Produces<CartView>();

        carts.MapDelete("/current", async (HttpContext ctx, ISender s, CancellationToken ct) =>
            {
                var (id, problem) = CartOwner.Resolve(ctx, required: true);
                if (problem is not null) return problem;
                await s.Send(new ClearCartCommand(id!), ct);
                return Results.NoContent();
            })
            .WithName("ClearCart").WithSummary("Empty the cart.").Produces(StatusCodes.Status204NoContent);

        carts.MapPost("/merge", async (MergeRequest body, HttpContext ctx, ISender s, CancellationToken ct) =>
                CartOwner.IsGuestId(body.GuestCartId)
                    ? Results.Ok(await s.Send(new MergeCartsCommand(CartOwner.UserCartId(ctx), body.GuestCartId), ct))
                    : Problems.Build(ctx, 400, "CART_ID_INVALID", "guestCartId must be a ULID."))
            .RequireAuthorization()
            .WithName("MergeCart").WithSummary("Merge a guest cart into the signed-in user's cart (after login).")
            .Produces<CartView>();
    }

    private static async Task<IResult> Run(HttpContext ctx, Func<string, Task<CartView>> action)
    {
        var (id, problem) = CartOwner.Resolve(ctx, required: true);
        return problem ?? Results.Ok(await action(id!));
    }
}
