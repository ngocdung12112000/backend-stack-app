using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Consumers;
using Cart.Application;
using Cart.Domain;
using MediatR;
using StackExchange.Redis;

namespace Cart.Infrastructure;

public static class CatalogEvents
{
    public const string Topic = "catalog.product-events";
    public const string ProductUpdated = "catalog.product-updated.v1";
    public const string ProductDeleted = "catalog.product-deleted.v1";
}

/// <summary>The part of the product snapshot the cart keeps a copy of. It carries the new prices as well.</summary>
public sealed record ProductData(
    Guid ProductId, long Version, string Status, string Name, string Slug,
    IReadOnlyList<VariantData>? Variants, IReadOnlyList<ImageData>? Images);

public sealed record VariantData(string Sku, decimal Price, bool IsActive);
public sealed record ImageData(string Url, string? ThumbUrl, int Sort);
public sealed record DeletedData(Guid ProductId, long Version);

public sealed class ProductUpdatedHandler(ISender sender) : IEventHandler
{
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        var product = envelope.DataAs<ProductData>();
        if (product.ProductId == Guid.Empty || product.Variants is null)
            throw new PoisonMessageException($"The data of {envelope.Type} has no productId or variants.");

        var published = string.Equals(product.Status, "published", StringComparison.OrdinalIgnoreCase);
        var image = product.Images?.OrderBy(i => i.Sort).FirstOrDefault();
        await sender.Send(new ApplyProductCommand(new ProductChange(
            product.ProductId, product.Version, product.Name, product.Slug, image?.ThumbUrl ?? image?.Url,
            product.Variants.ToDictionary(v => v.Sku, v => new VariantChange(v.Price, published && v.IsActive)))), ct);
    }
}

public sealed class ProductDeletedHandler(ISender sender) : IEventHandler
{
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        var data = envelope.DataAs<DeletedData>();
        if (data.ProductId == Guid.Empty) throw new PoisonMessageException($"The data of {envelope.Type} has no productId.");
        await sender.Send(new ProductDeletedCommand(data.ProductId, data.Version), ct);
    }
}

/// <summary>
/// The cart has no database, so the inbox lives in Redis. It only saves work: applying an event twice changes nothing,
/// because every line remembers the product version it has.
/// </summary>
public sealed class RedisInboxStore(IConnectionMultiplexer redis) : IInboxStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    public async Task<bool> ExecuteOnceAsync(Guid messageId, string consumer, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        RedisKey key = $"cart:inbox:{consumer}:{messageId:N}";
        if (await redis.GetDatabase().KeyExistsAsync(key)) return false;

        await work(ct);
        await redis.GetDatabase().StringSetAsync(key, 1, Retention);
        return true;
    }
}
