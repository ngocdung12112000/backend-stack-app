namespace Search.Application.Search;

public enum SearchSort
{
    Relevance,
    PriceAsc,
    PriceDesc,
    Newest,
    BestSelling,
    TopRated,
}

/// <summary>What a shopper asked for (F04 section 4). Every filter is optional.</summary>
public sealed record ProductSearchQuery(
    string? Q = null,
    string? Category = null,
    IReadOnlyList<string>? Brands = null,
    decimal? MinPrice = null,
    decimal? MaxPrice = null,
    double? MinRating = null,
    bool? InStock = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Attributes = null,
    SearchSort Sort = SearchSort.Relevance,
    int Page = 1,
    int PageSize = 24,
    IReadOnlyList<string>? Facets = null);

public sealed class SearchOptions
{
    public const string Section = "Search";

    /// <summary>Width of one bar of the price facet.</summary>
    public decimal PriceBucketSize { get; set; } = 100m;

    public string Currency { get; set; } = "USD";

    public int MaxPageSize { get; set; } = 48;

    /// <summary>Deep paging limit: <c>page * pageSize</c> may not pass this (F04 section 3).</summary>
    public int MaxResultWindow { get; set; } = 1200;
}

public sealed record SearchProductCard(
    Guid Id, string Slug, string Name, string? BrandName, decimal? Price, string Currency,
    string? ImageUrl, double RatingAvg, int RatingCount, bool InStock);

public sealed record FacetValue(string Value, long Count);

public sealed record PriceBucket(decimal From, decimal To, long Count);

/// <summary>Products rated <c>From</c> stars or more.</summary>
public sealed record RatingBucket(double From, long Count);

/// <summary><c>Attributes</c> holds one entry for each name asked for with <c>facet</c>.</summary>
public sealed record SearchFacets(
    IReadOnlyList<FacetValue> Brands, IReadOnlyList<PriceBucket> Price, IReadOnlyList<RatingBucket> Rating,
    IReadOnlyDictionary<string, IReadOnlyList<FacetValue>>? Attributes = null);

public sealed record ProductSearchResult(
    IReadOnlyList<SearchProductCard> Items, long Total, int Page, int PageSize, SearchFacets Facets, string? Suggestion);

public sealed record AutocompleteProduct(string Slug, string Name, string? ImageUrl, decimal? Price, string Currency);

public sealed record AutocompleteBrand(string Name);

public sealed record AutocompleteCategory(string Slug);

public sealed record AutocompleteResult(
    IReadOnlyList<AutocompleteProduct> Products, IReadOnlyList<AutocompleteCategory> Categories, IReadOnlyList<AutocompleteBrand> Brands);

/// <summary>Elasticsearch cannot answer (down, or the index is not set up yet). Mapped to 503.</summary>
public sealed class SearchUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface IProductSearcher
{
    /// <summary>When nothing matches a text query, the result also carries a "Did you mean" suggestion if there is one.</summary>
    Task<ProductSearchResult> SearchAsync(ProductSearchQuery query, CancellationToken ct);

    Task<AutocompleteResult> AutocompleteAsync(string text, CancellationToken ct);
}
