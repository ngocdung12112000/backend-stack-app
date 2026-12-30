using System.Text.Json.Nodes;
using Search.Application.Search;

namespace Search.Infrastructure.Querying;

/// <summary>
/// Builds the Elasticsearch request bodies (F04 section 3). Text and category narrow the result and its facets; every other filter
/// sits in <c>post_filter</c>, and each facet applies all filters except its own, so choosing a brand keeps the other brands visible.
/// </summary>
public static class ProductSearchQueryBuilder
{
    private static readonly string[] TextFields = ["name^3", "name.ac^2", "brand^2", "tags", "description"];

    public static JsonObject Search(ProductSearchQuery q, SearchOptions options)
    {
        var text = q.Q?.Trim();
        var hasText = !string.IsNullOrEmpty(text);

        var filter = new JsonArray();
        if (!string.IsNullOrEmpty(q.Category)) filter.Add(Term("categoryPath", q.Category));
        var bool_ = new JsonObject { ["filter"] = filter };

        JsonNode query;
        if (hasText)
        {
            bool_["must"] = new JsonArray(new JsonObject
            {
                ["multi_match"] = new JsonObject
                {
                    ["query"] = text,
                    ["fields"] = new JsonArray(TextFields.Select(f => (JsonNode)f).ToArray()),
                    ["type"] = "best_fields",
                    ["fuzziness"] = "AUTO",
                    ["operator"] = "and",
                },
            });
            query = new JsonObject
            {
                ["function_score"] = new JsonObject
                {
                    ["query"] = new JsonObject { ["bool"] = bool_ },
                    ["functions"] = Boosts(),
                    ["score_mode"] = "sum",
                    ["boost_mode"] = "sum",
                },
            };
        }
        else
        {
            query = new JsonObject { ["bool"] = bool_ };
        }

        var selected = Selected(q);
        var body = new JsonObject
        {
            ["query"] = query,
            ["from"] = (q.Page - 1) * q.PageSize,
            ["size"] = q.PageSize,
            ["track_total_hits"] = true,
            ["sort"] = Sort(q.Sort, hasText),
            ["aggs"] = new JsonObject
            {
                ["brands"] = Facet(selected, "brands", new JsonObject { ["terms"] = new JsonObject { ["field"] = "brand", ["size"] = 20 } }),
                ["price"] = Facet(selected, "price", new JsonObject
                {
                    ["histogram"] = new JsonObject { ["field"] = "minPrice", ["interval"] = options.PriceBucketSize, ["min_doc_count"] = 1 },
                }),
                ["rating"] = Facet(selected, "rating", new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["field"] = "ratingAvg",
                        ["ranges"] = new JsonArray(new JsonObject { ["from"] = 4 }, new JsonObject { ["from"] = 3 }),
                    },
                }),
            },
        };

        foreach (var key in (q.Facets ?? []).Distinct())
            body["aggs"]!["attr." + key] = Facet(selected, "attr." + key,
                new JsonObject { ["terms"] = new JsonObject { ["field"] = "attributes." + key, ["size"] = 20 } });

        var all = selected.Select(s => s.Clause()).ToList();
        if (all.Count > 0)
            body["post_filter"] = new JsonObject { ["bool"] = new JsonObject { ["filter"] = new JsonArray(all.ToArray()) } };
        return body;
    }

    /// <summary>Products whose name starts like the text, plus the commonest brands and categories among them.</summary>
    public static JsonObject Autocomplete(string text) => new()
    {
        ["size"] = 5,
        ["_source"] = new JsonArray("slug", "name", "imageUrl", "minPrice"),
        ["query"] = new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["should"] = new JsonArray(new JsonObject
                {
                    ["match_bool_prefix"] = new JsonObject
                    {
                        ["name.ac"] = new JsonObject { ["query"] = text, ["operator"] = "and" },
                    },
                }),
                ["minimum_should_match"] = 1,
            },
        },
        ["aggs"] = new JsonObject
        {
            ["brands"] = new JsonObject { ["terms"] = new JsonObject { ["field"] = "brand", ["size"] = 3 } },
            ["categories"] = new JsonObject { ["terms"] = new JsonObject { ["field"] = "categoryPath", ["size"] = 3 } },
        },
    };

    public static JsonObject DidYouMean(string text) => new()
    {
        ["size"] = 0,
        ["suggest"] = new JsonObject
        {
            ["did_you_mean"] = new JsonObject
            {
                ["text"] = text,
                ["phrase"] = new JsonObject
                {
                    ["field"] = "name",
                    ["size"] = 1,
                    ["direct_generator"] = new JsonArray(new JsonObject { ["field"] = "name", ["suggest_mode"] = "missing" }),
                },
            },
        },
    };

    private sealed record Selection(string Facet, Func<JsonNode> Clause);

    private static List<Selection> Selected(ProductSearchQuery q)
    {
        var list = new List<Selection>();
        if (q.Brands is { Count: > 0 })
            list.Add(new("brands", () => Terms("brand", q.Brands)));
        if (q.MinPrice is not null || q.MaxPrice is not null)
            list.Add(new("price", () =>
            {
                var range = new JsonObject();
                if (q.MinPrice is { } min) range["gte"] = min;
                if (q.MaxPrice is { } max) range["lte"] = max;
                return new JsonObject { ["range"] = new JsonObject { ["minPrice"] = range } };
            }));
        if (q.MinRating is { } rating)
            list.Add(new("rating", () => new JsonObject { ["range"] = new JsonObject { ["ratingAvg"] = new JsonObject { ["gte"] = rating } } }));
        if (q.InStock is true)
            list.Add(new("inStock", () => Term("inStock", true)));
        foreach (var (key, values) in q.Attributes ?? new Dictionary<string, IReadOnlyList<string>>())
            if (values.Count > 0) list.Add(new("attr." + key, () => Terms("attributes." + key, values)));
        return list;
    }

    /// <summary>A filter aggregation holding every selected filter but the facet's own.</summary>
    private static JsonObject Facet(List<Selection> selected, string name, JsonObject values)
    {
        var others = selected.Where(s => s.Facet != name).Select(s => s.Clause()).ToList();
        JsonNode filter = others.Count switch
        {
            0 => new JsonObject { ["match_all"] = new JsonObject() },
            1 => others[0],
            _ => new JsonObject { ["bool"] = new JsonObject { ["filter"] = new JsonArray(others.ToArray()) } },
        };
        return new JsonObject { ["filter"] = filter, ["aggs"] = new JsonObject { ["values"] = values } };
    }

    private static JsonArray Boosts() => new(
        new JsonObject { ["field_value_factor"] = new JsonObject { ["field"] = "soldCount", ["modifier"] = "log1p", ["factor"] = 0.1, ["missing"] = 0 } },
        new JsonObject { ["field_value_factor"] = new JsonObject { ["field"] = "ratingAvg", ["modifier"] = "none", ["factor"] = 0.2, ["missing"] = 0 } },
        new JsonObject { ["filter"] = Term("inStock", true), ["weight"] = 0.5 });

    private static JsonArray Sort(SearchSort sort, bool hasText)
    {
        var tie = new JsonObject { ["id"] = "asc" };
        var newest = new JsonObject { ["publishedAt"] = new JsonObject { ["order"] = "desc" } };
        return sort switch
        {
            SearchSort.PriceAsc => new(Price("asc"), tie),
            SearchSort.PriceDesc => new(Price("desc"), tie),
            SearchSort.BestSelling => new(Desc("soldCount"), tie),
            SearchSort.TopRated => new(Desc("ratingAvg"), Desc("ratingCount"), tie),
            SearchSort.Relevance when hasText => new("_score", newest, tie),
            _ => new(newest, tie),
        };

        static JsonObject Price(string order) => new() { ["minPrice"] = new JsonObject { ["order"] = order, ["missing"] = "_last" } };
        static JsonObject Desc(string field) => new() { [field] = new JsonObject { ["order"] = "desc" } };
    }

    private static JsonObject Term(string field, JsonNode value) => new() { ["term"] = new JsonObject { [field] = value } };

    private static JsonObject Terms(string field, IEnumerable<string> values) =>
        new() { ["terms"] = new JsonObject { [field] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) } };
}
