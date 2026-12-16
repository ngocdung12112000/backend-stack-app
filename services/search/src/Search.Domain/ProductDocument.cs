using System.Text.Json;

namespace Search.Domain;

/// <summary>
/// One document of the <c>products</c> index (docs/03 section 5.1). The mapping is <c>dynamic: strict</c>, so every property here
/// must exist in the mapping.
/// </summary>
public sealed record ProductDocument
{
    public required string Id { get; init; }
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? Brand { get; init; }
    public IReadOnlyList<string> CategoryIds { get; init; } = [];
    public IReadOnlyList<string> CategoryPath { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> Attributes { get; init; } = new Dictionary<string, JsonElement>();
    public decimal? MinPrice { get; init; }
    public decimal? MaxPrice { get; init; }

    /// <summary>False until inventory publishes stock events (F05): there is no known available SKU yet.</summary>
    public bool InStock { get; init; }

    public double RatingAvg { get; init; }
    public int RatingCount { get; init; }

    /// <summary>No source yet (orders arrive in Phase 3).</summary>
    public int SoldCount { get; init; }

    public string? ImageUrl { get; init; }
    public DateTime? PublishedAt { get; init; }
    public IReadOnlyList<ProductDocumentVariant> Variants { get; init; } = [];

    /// <summary>The denormalised document of a snapshot. Prices and variants cover active variants only.</summary>
    public static ProductDocument From(ProductSnapshot snapshot)
    {
        var variants = (snapshot.Variants ?? []).Where(v => v.IsActive)
            .Select(v => new ProductDocumentVariant(v.Sku ?? string.Empty, v.Price, v.Options ?? new Dictionary<string, string>()))
            .ToList();

        return new ProductDocument
        {
            Id = snapshot.ProductId.ToString(),
            Slug = snapshot.Slug ?? string.Empty,
            Name = snapshot.Name ?? string.Empty,
            Description = snapshot.Description,
            Brand = snapshot.Brand?.Name,
            CategoryIds = (snapshot.CategoryIds ?? []).Select(id => id.ToString()).ToList(),
            CategoryPath = snapshot.CategoryPath ?? [],
            Tags = snapshot.Tags ?? [],
            Attributes = snapshot.Attributes ?? new Dictionary<string, JsonElement>(),
            MinPrice = variants.Count == 0 ? null : variants.Min(v => v.Price),
            MaxPrice = variants.Count == 0 ? null : variants.Max(v => v.Price),
            RatingAvg = snapshot.Rating?.Average ?? 0,
            RatingCount = snapshot.Rating?.Count ?? 0,
            ImageUrl = snapshot.Images?.OrderBy(i => i.Sort).FirstOrDefault()?.Url,
            PublishedAt = snapshot.PublishedAt,
            Variants = variants,
        };
    }
}

public sealed record ProductDocumentVariant(string Sku, decimal Price, IReadOnlyDictionary<string, string> Options);
