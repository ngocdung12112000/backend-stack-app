using System.Text.Json;
using Cart.Application;
using Cart.Domain;
using StackExchange.Redis;

namespace Cart.Infrastructure;

/// <summary>
/// <c>cart:{id}</c> holds one JSON line per SKU, <c>cart:meta:{id}</c> the currency and a revision, and
/// <c>cart:product:{productId}</c> the carts that hold a product. A write is a MULTI that only runs while the revision it
/// read is still there, otherwise the change is computed again.
/// </summary>
public sealed class RedisCartStore(IConnectionMultiplexer redis) : ICartStore
{
    private const string Revision = "rev";
    private const string CurrencyField = "currency";
    private const int Attempts = 40;
    public const string UserPrefix = "u-";
    public static readonly TimeSpan GuestTtl = TimeSpan.FromDays(7);
    public static readonly TimeSpan UserTtl = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static RedisKey Lines(string cartId) => $"cart:{cartId}";
    public static RedisKey Meta(string cartId) => $"cart:meta:{cartId}";
    public static RedisKey ProductIndex(Guid productId) => $"cart:product:{productId:N}";
    private static TimeSpan Ttl(string cartId) => cartId.StartsWith(UserPrefix, StringComparison.Ordinal) ? UserTtl : GuestTtl;

    private IDatabase Db => redis.GetDatabase();

    private sealed record Loaded(ShoppingCart Cart, RedisValue Revision, IReadOnlyList<string> Skus);

    private async Task<Loaded> LoadAsync(string cartId)
    {
        // The revision is read first: a write in between is then caught by the condition.
        var meta = await Db.HashGetAsync(Meta(cartId), [Revision, CurrencyField]);
        var entries = await Db.HashGetAllAsync(Lines(cartId));
        var lines = entries.Select(e => JsonSerializer.Deserialize<CartLine>((string)e.Value!, Json)!).ToList();
        var cart = new ShoppingCart(lines, meta[1].IsNull ? "USD" : meta[1]!);
        return new Loaded(cart, meta[0], [.. lines.Select(l => l.Sku)]);
    }

    private static Condition Unchanged(string cartId, RedisValue revision) =>
        revision.IsNull ? Condition.HashNotExists(Meta(cartId), Revision) : Condition.HashEqual(Meta(cartId), Revision, revision);

    private static void Queue(ITransaction tran, string cartId, Loaded before, ShoppingCart cart, bool byBuyer)
    {
        if (cart.Lines.Count == 0)
        {
            _ = tran.KeyDeleteAsync([Lines(cartId), Meta(cartId)]);
            return;
        }

        var removed = before.Skus.Except(cart.Lines.Select(l => l.Sku)).Select(s => (RedisValue)s).ToArray();
        if (removed.Length > 0) _ = tran.HashDeleteAsync(Lines(cartId), removed);
        _ = tran.HashSetAsync(Lines(cartId), [.. cart.Lines.Select(l => new HashEntry(l.Sku, JsonSerializer.Serialize(l, Json)))]);
        _ = tran.HashSetAsync(Meta(cartId),
            [new(Revision, Guid.NewGuid().ToString("N")), new(CurrencyField, cart.Currency)]);
        if (!byBuyer) return;

        _ = tran.KeyExpireAsync(Lines(cartId), Ttl(cartId));
        _ = tran.KeyExpireAsync(Meta(cartId), Ttl(cartId));
        foreach (var productId in cart.Lines.Select(l => l.ProductId).Distinct())
        {
            _ = tran.SetAddAsync(ProductIndex(productId), cartId);
            _ = tran.KeyExpireAsync(ProductIndex(productId), UserTtl);
        }
    }

    public async Task<ShoppingCart> GetAsync(string cartId, CancellationToken ct) => (await LoadAsync(cartId)).Cart;

    public async Task<ShoppingCart> UpdateAsync(string cartId, bool byBuyer, Func<ShoppingCart, bool> change, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var loaded = await LoadAsync(cartId);
            if (!change(loaded.Cart)) return loaded.Cart;

            var tran = Db.CreateTransaction();
            tran.AddCondition(Unchanged(cartId, loaded.Revision));
            Queue(tran, cartId, loaded, loaded.Cart, byBuyer);
            if (await tran.ExecuteAsync()) return loaded.Cart;
            await Task.Delay(Random.Shared.Next(1, 5 + attempt), ct);
        }

        throw new RedisException($"The cart kept changing; gave up after {Attempts} attempts.");
    }

    public async Task<ShoppingCart> MergeAsync(string guestCartId, string userCartId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var guest = await LoadAsync(guestCartId);
            var user = await LoadAsync(userCartId);
            if (guest.Cart.Lines.Count == 0) return user.Cart;

            user.Cart.MergeFrom(guest.Cart);
            var tran = Db.CreateTransaction();
            tran.AddCondition(Unchanged(guestCartId, guest.Revision));
            tran.AddCondition(Unchanged(userCartId, user.Revision));
            Queue(tran, userCartId, user, user.Cart, byBuyer: true);
            _ = tran.KeyDeleteAsync([Lines(guestCartId), Meta(guestCartId)]);
            if (await tran.ExecuteAsync()) return user.Cart;
            await Task.Delay(Random.Shared.Next(1, 5 + attempt), ct);
        }

        throw new RedisException($"The carts kept changing; gave up after {Attempts} attempts.");
    }

    public Task ClearAsync(string cartId, CancellationToken ct) => Db.KeyDeleteAsync([Lines(cartId), Meta(cartId)]);

    public async Task<IReadOnlyList<string>> CartsWithProductAsync(Guid productId, CancellationToken ct) =>
        [.. (await Db.SetMembersAsync(ProductIndex(productId))).Select(v => (string)v!)];

    public async Task ForgetIfGoneAsync(Guid productId, string cartId, CancellationToken ct)
    {
        var tran = Db.CreateTransaction();
        tran.AddCondition(Condition.KeyNotExists(Meta(cartId)));
        _ = tran.SetRemoveAsync(ProductIndex(productId), cartId);
        await tran.ExecuteAsync();
    }
}
