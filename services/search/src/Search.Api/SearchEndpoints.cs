using FluentValidation.Results;
using MediatR;
using Search.Application.Popular;
using Search.Application.Search;

namespace Search.Api;

public static class SearchEndpoints
{
    private const string AttributePrefix = "attr.";

    public static void MapSearchEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/v1/search").WithTags("Search");

        api.MapGet("/products", async (HttpContext http, ISender sender, CancellationToken ct,
                string? q, string? category, string[]? brand, decimal? minPrice, decimal? maxPrice, double? rating, bool? inStock,
                string? sort, string[]? facet, int page = 1, int pageSize = 24) =>
            {
                var query = new ProductSearchQuery(
                    q, category, brand, minPrice, maxPrice, rating, inStock, Attributes(http.Request.Query), ParseSort(sort), page, pageSize, facet);
                return Results.Ok(await sender.Send(new SearchProductsQuery(query), ct));
            })
            .WithName("SearchProducts")
            .WithSummary("Full-text product search with facets. Repeat brand and attr.<name> for several values, and facet=<name> to get the counts of an attribute; sort is relevance|price_asc|price_desc|newest|best_selling|top_rated.")
            .Produces<ProductSearchResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        api.MapGet("/popular", async (ISender sender, CancellationToken ct) =>
                Results.Ok(await sender.Send(new PopularSearchesQuery(), ct)))
            .WithName("SearchPopular")
            .WithSummary("The 10 most searched queries of the last 7 days.")
            .Produces<PopularSearchesResult>();

        api.MapGet("/autocomplete", async (string? q, ISender sender, CancellationToken ct) =>
                Results.Ok(await sender.Send(new AutocompleteQuery(q ?? string.Empty), ct)))
            .WithName("SearchAutocomplete")
            .WithSummary("Suggestions after 2 characters: up to 5 products, 3 categories and 3 brands.")
            .Produces<AutocompleteResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static SearchSort ParseSort(string? sort) => sort?.ToLowerInvariant() switch
    {
        null or "" or "relevance" => SearchSort.Relevance,
        "price_asc" => SearchSort.PriceAsc,
        "price_desc" => SearchSort.PriceDesc,
        "newest" => SearchSort.Newest,
        "best_selling" => SearchSort.BestSelling,
        "top_rated" => SearchSort.TopRated,
        _ => throw new FluentValidation.ValidationException([new ValidationFailure("sort", "Unknown sort.")]),
    };

    /// <summary>Every <c>attr.&lt;name&gt;=value</c> parameter; the name is checked by the validator.</summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? Attributes(IQueryCollection query)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var (key, values) in query)
            if (key.StartsWith(AttributePrefix, StringComparison.OrdinalIgnoreCase))
                result[key[AttributePrefix.Length..]] = values.Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();
        return result.Count == 0 ? null : result;
    }
}
