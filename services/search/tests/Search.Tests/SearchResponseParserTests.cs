using Search.Application.Search;
using Search.Infrastructure.Querying;

namespace Search.Tests;

public class SearchResponseParserTests
{
    private static readonly SearchOptions Options = new() { Currency = "EUR", PriceBucketSize = 50m };

    private const string Response = """
        {
          "hits": {
            "total": { "value": 2, "relation": "eq" },
            "hits": [
              { "_id": "0193f1c2-0000-7000-8000-000000000001",
                "_source": { "id": "0193f1c2-0000-7000-8000-000000000001", "slug": "macbook-air", "name": "MacBook Air", "brand": "Apple",
                             "minPrice": 999.5, "imageUrl": "https://img/a.jpg", "ratingAvg": 4.5, "ratingCount": 12, "inStock": true } },
              { "_id": "0193f1c2-0000-7000-8000-000000000002",
                "_source": { "id": "0193f1c2-0000-7000-8000-000000000002", "slug": "thinkpad", "name": "ThinkPad",
                             "ratingAvg": 0, "ratingCount": 0, "inStock": false } }
            ]
          },
          "aggregations": {
            "brands": { "doc_count": 2, "values": { "buckets": [ { "key": "Apple", "doc_count": 1 }, { "key": "Lenovo", "doc_count": 1 } ] } },
            "price": { "doc_count": 2, "values": { "buckets": [ { "key": 950.0, "doc_count": 1 } ] } },
            "rating": { "doc_count": 2, "values": { "buckets": [ { "key": "4.0-*", "from": 4.0, "doc_count": 1 }, { "key": "3.0-*", "from": 3.0, "doc_count": 1 } ] } }
          }
        }
        """;

    [Fact]
    public void Items_BecomeProductCards_WithMissingFieldsTolerated()
    {
        var result = SearchResponseParser.Search(Response, Options, page: 2, pageSize: 24, suggestion: null);

        result.Total.Should().Be(2);
        result.Page.Should().Be(2);
        result.PageSize.Should().Be(24);
        var first = result.Items[0];
        first.Should().BeEquivalentTo(new SearchProductCard(
            Guid.Parse("0193f1c2-0000-7000-8000-000000000001"), "macbook-air", "MacBook Air", "Apple", 999.5m, "EUR",
            "https://img/a.jpg", 4.5, 12, true));
        result.Items[1].BrandName.Should().BeNull();
        result.Items[1].Price.Should().BeNull();
        result.Items[1].ImageUrl.Should().BeNull();
    }

    [Fact]
    public void Facets_ComeFromTheFilteredAggregations()
    {
        var facets = SearchResponseParser.Search(Response, Options, 1, 24, null).Facets;

        facets.Brands.Should().BeEquivalentTo([new FacetValue("Apple", 1), new FacetValue("Lenovo", 1)], o => o.WithStrictOrdering());
        facets.Price.Should().BeEquivalentTo([new PriceBucket(950m, 1000m, 1)]);
        facets.Rating.Should().BeEquivalentTo([new RatingBucket(4, 1), new RatingBucket(3, 1)], o => o.WithStrictOrdering());
    }

    [Fact]
    public void Suggestion_IsPassedThrough()
    {
        SearchResponseParser.Search(Response, Options, 1, 24, "macbook").Suggestion.Should().Be("macbook");
    }

    [Fact]
    public void DidYouMean_TakesTheBestOption_OrNull()
    {
        SearchResponseParser.Suggestion("""{"suggest":{"did_you_mean":[{"options":[{"text":"macbook","score":0.9}]}]}}""").Should().Be("macbook");
        SearchResponseParser.Suggestion("""{"suggest":{"did_you_mean":[{"options":[]}]}}""").Should().BeNull();
    }

    [Fact]
    public void Autocomplete_ReadsProductsBrandsAndCategories()
    {
        const string body = """
            { "hits": { "hits": [ { "_source": { "slug": "macbook-air", "name": "MacBook Air", "imageUrl": "https://img/a.jpg", "minPrice": 999.5 } } ] },
              "aggregations": { "brands": { "buckets": [ { "key": "Apple", "doc_count": 3 } ] },
                                "categories": { "buckets": [ { "key": "laptops", "doc_count": 3 } ] } } }
            """;

        var result = SearchResponseParser.Autocomplete(body, Options);

        result.Products.Should().BeEquivalentTo([new AutocompleteProduct("macbook-air", "MacBook Air", "https://img/a.jpg", 999.5m, "EUR")]);
        result.Brands.Should().BeEquivalentTo([new AutocompleteBrand("Apple")]);
        result.Categories.Should().BeEquivalentTo([new AutocompleteCategory("laptops")]);
    }

    [Fact]
    public void AttributeFacets_AreReadByName_AndEmptyOnesAreKept()
    {
        const string json = """
            {"hits":{"total":{"value":0},"hits":[]},"aggregations":{
              "attr.ram":{"values":{"buckets":[{"key":"16","doc_count":2}]}},
              "attr.colour":{"values":{"buckets":[]}}}}
            """;

        var attributes = SearchResponseParser.Search(json, Options, 1, 24, null).Facets.Attributes!;

        attributes.Keys.Should().BeEquivalentTo("ram", "colour");
        attributes["ram"].Should().Equal(new FacetValue("16", 2));
        attributes["colour"].Should().BeEmpty();
    }
}
