using System.Text.Json;
using Search.Application.Search;

namespace Search.Infrastructure.Querying;

/// <summary>Reads Elasticsearch answers into the API shapes. Missing fields are tolerated: a product may lack a brand, a price or an image.</summary>
public static class SearchResponseParser
{
    public static ProductSearchResult Search(string json, SearchOptions options, int page, int pageSize, string? suggestion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var hits = root.GetProperty("hits");
        var items = hits.GetProperty("hits").EnumerateArray().Select(h => Card(h, options)).ToList();
        var total = hits.GetProperty("total").GetProperty("value").GetInt64();

        var brands = Buckets(root, "brands").Select(b => new FacetValue(b.GetProperty("key").GetString() ?? "", Count(b))).ToList();
        var price = Buckets(root, "price").Select(b =>
        {
            var from = (decimal)b.GetProperty("key").GetDouble();
            return new PriceBucket(from, from + options.PriceBucketSize, Count(b));
        }).ToList();
        var rating = Buckets(root, "rating").Select(b => new RatingBucket(b.GetProperty("from").GetDouble(), Count(b))).ToList();

        return new ProductSearchResult(items, total, page, pageSize, new SearchFacets(brands, price, rating, Attributes(root)), suggestion);
    }

    private const string AttributePrefix = "attr.";

    private static Dictionary<string, IReadOnlyList<FacetValue>> Attributes(JsonElement root) =>
        !root.TryGetProperty("aggregations", out var aggs) ? [] : aggs.EnumerateObject()
            .Where(a => a.Name.StartsWith(AttributePrefix, StringComparison.Ordinal))
            .ToDictionary(a => a.Name[AttributePrefix.Length..], a => (IReadOnlyList<FacetValue>)Buckets(root, a.Name)
                .Select(b => new FacetValue(b.GetProperty("key").GetString() ?? "", Count(b))).ToList());

    public static string? Suggestion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("suggest", out var suggest)
            || !suggest.TryGetProperty("did_you_mean", out var entries)
            || entries.GetArrayLength() == 0
            || !entries[0].TryGetProperty("options", out var options)
            || options.GetArrayLength() == 0) return null;
        return options[0].GetProperty("text").GetString();
    }

    public static AutocompleteResult Autocomplete(string json, SearchOptions options)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var products = root.GetProperty("hits").GetProperty("hits").EnumerateArray().Select(h =>
        {
            var s = h.GetProperty("_source");
            return new AutocompleteProduct(Str(s, "slug") ?? "", Str(s, "name") ?? "", Str(s, "imageUrl"), Money(s, "minPrice"), options.Currency);
        }).ToList();

        var aggs = root.TryGetProperty("aggregations", out var a) ? a : default;
        return new AutocompleteResult(
            products,
            Keys(aggs, "categories").Select(k => new AutocompleteCategory(k)).ToList(),
            Keys(aggs, "brands").Select(k => new AutocompleteBrand(k)).ToList());
    }

    private static SearchProductCard Card(JsonElement hit, SearchOptions options)
    {
        var s = hit.GetProperty("_source");
        return new SearchProductCard(
            Guid.Parse(hit.GetProperty("_id").GetString()!), Str(s, "slug") ?? "", Str(s, "name") ?? "", Str(s, "brand"),
            Money(s, "minPrice"), options.Currency, Str(s, "imageUrl"),
            s.TryGetProperty("ratingAvg", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0,
            s.TryGetProperty("ratingCount", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
            s.TryGetProperty("inStock", out var i) && i.ValueKind == JsonValueKind.True);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Money(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    private static long Count(JsonElement bucket) => bucket.GetProperty("doc_count").GetInt64();

    /// <summary>The buckets of a facet: <c>aggregations.{name}.values.buckets</c> (filter aggregation around the real one).</summary>
    private static IEnumerable<JsonElement> Buckets(JsonElement root, string name) =>
        root.TryGetProperty("aggregations", out var a) && a.TryGetProperty(name, out var f)
            && f.TryGetProperty("values", out var v) && v.TryGetProperty("buckets", out var b)
            ? b.EnumerateArray() : [];

    private static IEnumerable<string> Keys(JsonElement aggs, string name) =>
        aggs.ValueKind == JsonValueKind.Object && aggs.TryGetProperty(name, out var f) && f.TryGetProperty("buckets", out var b)
            ? b.EnumerateArray().Select(x => x.GetProperty("key").GetString() ?? "") : [];
}
