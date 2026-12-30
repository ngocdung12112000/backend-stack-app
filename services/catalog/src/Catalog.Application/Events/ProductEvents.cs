using System.Text.Json;
using Catalog.Application.Products;
using Catalog.Domain;

namespace Catalog.Application.Events;

/// <summary>One event about a product, ready for the outbox. <c>Payload</c> is the event <c>data</c> as JSON.</summary>
public sealed record ProductEvent(string Topic, string EventType, Guid ProductId, string Payload);

/// <summary>
/// What catalog publishes (docs/04 section 3; schemas in <c>contracts/events/catalog.*</c>). Every change goes to
/// <see cref="Topic"/> and the latest state of the product to the compacted <see cref="SnapshotTopic"/>.
/// </summary>
public static class ProductEvents
{
    public const string Topic = "catalog.product-events";
    public const string SnapshotTopic = "catalog.product-snapshot";

    public const string CreatedType = "catalog.product-created.v1";
    public const string UpdatedType = "catalog.product-updated.v1";
    public const string PriceChangedType = "catalog.product-price-changed.v1";
    public const string DeletedType = "catalog.product-deleted.v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ProductEvent> Created(Product product, string currency)
    {
        var snapshot = Serialize(Snapshot(product, currency));
        return [new(Topic, CreatedType, product.Id, snapshot), new(SnapshotTopic, CreatedType, product.Id, snapshot)];
    }

    /// <param name="oldPrices">SKU to price before the change. New and removed SKUs are not price changes.</param>
    public static IReadOnlyList<ProductEvent> Changed(Product product, IReadOnlyDictionary<string, decimal> oldPrices, string currency)
    {
        var snapshot = Serialize(Snapshot(product, currency));
        var events = new List<ProductEvent> { new(Topic, UpdatedType, product.Id, snapshot) };
        foreach (var variant in product.Variants)
        {
            if (oldPrices.TryGetValue(variant.Sku, out var oldPrice) && oldPrice != variant.Price)
                events.Add(new(Topic, PriceChangedType, product.Id,
                    Serialize(new PriceChanged(product.Id, variant.Sku, oldPrice, variant.Price, product.Version))));
        }

        events.Add(new(SnapshotTopic, UpdatedType, product.Id, snapshot));
        return events;
    }

    /// <summary>Archiving removes the product from the storefront. The snapshot stays (status archived, no tombstone).</summary>
    public static IReadOnlyList<ProductEvent> Archived(Product product, string currency) =>
    [
        new(Topic, DeletedType, product.Id, Serialize(new Deleted(product.Id, product.Version))),
        new(SnapshotTopic, UpdatedType, product.Id, Serialize(Snapshot(product, currency))),
    ];

    /// <summary>The snapshot of a product as JSON: the same shape as the data of <see cref="UpdatedType"/>.</summary>
    public static JsonElement SnapshotJson(Product product, string currency) => JsonSerializer.SerializeToElement(Snapshot(product, currency), Json);

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    private static ProductSnapshot Snapshot(Product p, string currency)
    {
        var admin = p.ToAdmin(currency);
        return new ProductSnapshot(
            p.Id, p.Slug, p.Name, p.Status.ToString().ToLowerInvariant(), admin.Brand, p.CategoryIds, p.CategoryPath,
            p.Description, p.Attributes, admin.Options, admin.Variants, admin.Images, p.Tags, admin.Rating, p.MinPrice,
            currency, p.Version, p.CreatedAt, p.UpdatedAt, p.PublishedAt);
    }

    private sealed record ProductSnapshot(
        Guid ProductId, string Slug, string Name, string Status, BrandRefDto? Brand, IReadOnlyList<Guid> CategoryIds,
        IReadOnlyList<string> CategoryPath, string? Description, IReadOnlyDictionary<string, object?> Attributes,
        IReadOnlyList<OptionDto> Options, IReadOnlyList<VariantDto> Variants, IReadOnlyList<ImageDto> Images,
        IReadOnlyList<string> Tags, RatingDto Rating, decimal? MinPrice, string Currency, long Version,
        DateTime CreatedAt, DateTime UpdatedAt, DateTime? PublishedAt);

    private sealed record PriceChanged(Guid ProductId, string Sku, decimal OldPrice, decimal NewPrice, long Version);

    private sealed record Deleted(Guid ProductId, long Version);
}
