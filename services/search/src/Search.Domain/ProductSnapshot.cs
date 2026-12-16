using System.Text.Json;

namespace Search.Domain;

/// <summary>
/// The fields search reads from catalog's product snapshot (<c>contracts/events/catalog.product-updated.v1</c>). Search keeps its
/// own copy of the contract: services never share domain types, and unknown fields are ignored.
/// </summary>
public sealed record ProductSnapshot
{
    public Guid ProductId { get; init; }
    public string? Slug { get; init; }
    public string? Name { get; init; }
    public string? Status { get; init; }
    public string? Description { get; init; }
    public BrandSnapshot? Brand { get; init; }
    public IReadOnlyList<Guid>? CategoryIds { get; init; }
    public IReadOnlyList<string>? CategoryPath { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Attributes { get; init; }
    public IReadOnlyList<VariantSnapshot>? Variants { get; init; }
    public IReadOnlyList<ImageSnapshot>? Images { get; init; }
    public RatingSnapshot? Rating { get; init; }

    /// <summary>Grows with every change of the product. Becomes the external version of the search document.</summary>
    public long Version { get; init; }

    public DateTime? PublishedAt { get; init; }
}

public sealed record BrandSnapshot(string? Name);

public sealed record VariantSnapshot(string? Sku, decimal Price, bool IsActive, IReadOnlyDictionary<string, string>? Options);

public sealed record ImageSnapshot(string? Url, int Sort);

public sealed record RatingSnapshot(double Average, int Count);
