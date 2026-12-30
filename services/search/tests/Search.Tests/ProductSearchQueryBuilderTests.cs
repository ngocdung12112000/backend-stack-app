using System.Text.Json.Nodes;
using Search.Application.Search;
using Search.Infrastructure.Querying;

namespace Search.Tests;

public class ProductSearchQueryBuilderTests
{
    private static readonly SearchOptions Options = new() { PriceBucketSize = 100m };

    private static JsonObject Build(ProductSearchQuery q) => ProductSearchQueryBuilder.Search(q, Options);

    private static string Json(JsonNode? node) => node?.ToJsonString() ?? "null";

    [Fact]
    public void Text_SearchesNameAndFriendsWithTypoToleranceAndAllTermsRequired()
    {
        var body = Build(new ProductSearchQuery(Q: "  macbook air "));

        var multiMatch = body["query"]!["function_score"]!["query"]!["bool"]!["must"]![0]!["multi_match"]!;
        multiMatch["query"]!.GetValue<string>().Should().Be("macbook air");
        multiMatch["fuzziness"]!.GetValue<string>().Should().Be("AUTO");
        multiMatch["operator"]!.GetValue<string>().Should().Be("and");
        multiMatch["fields"]!.AsArray().Select(f => f!.GetValue<string>())
            .Should().Equal("name^3", "name.ac^2", "brand^2", "tags", "description");
    }

    [Fact]
    public void Text_AddsPopularityRatingAndStockBoostsToTheScore()
    {
        var scored = Build(new ProductSearchQuery(Q: "phone"))["query"]!["function_score"]!;

        scored["boost_mode"]!.GetValue<string>().Should().Be("sum");
        var functions = Json(scored["functions"]);
        functions.Should().Contain("soldCount").And.Contain("log1p").And.Contain("ratingAvg").And.Contain("inStock");
    }

    [Fact]
    public void NoText_MatchesEverythingWithoutScoring_AndSortsNewestFirst()
    {
        var body = Build(new ProductSearchQuery());

        body["query"]!["function_score"].Should().BeNull();
        body["query"]!["bool"].Should().NotBeNull();
        Json(body["sort"]).Should().Be("""[{"publishedAt":{"order":"desc"}},{"id":"asc"}]""");
    }

    [Fact]
    public void Category_IsAFilterOnThePathNotAPostFilter()
    {
        var body = Build(new ProductSearchQuery(Category: "laptops"));

        Json(body["query"]!["bool"]!["filter"]).Should().Be("""[{"term":{"categoryPath":"laptops"}}]""");
        body["post_filter"].Should().BeNull();
    }

    [Fact]
    public void Paging_UsesFromAndSize_AndCountsAllHits()
    {
        var body = Build(new ProductSearchQuery(Page: 3, PageSize: 24));

        body["from"]!.GetValue<int>().Should().Be(48);
        body["size"]!.GetValue<int>().Should().Be(24);
        body["track_total_hits"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void SelectedFilters_GoToThePostFilter()
    {
        var q = new ProductSearchQuery(
            Brands: ["Apple", "Dell"], MinPrice: 500, MaxPrice: 2000, MinRating: 4, InStock: true,
            Attributes: new Dictionary<string, IReadOnlyList<string>> { ["ram"] = ["16", "32"] });

        var filters = Json(Build(q)["post_filter"]!["bool"]!["filter"]);

        filters.Should().Contain("""{"terms":{"brand":["Apple","Dell"]}}""");
        filters.Should().Contain("""{"range":{"minPrice":{"gte":500,"lte":2000}}}""");
        filters.Should().Contain("""{"range":{"ratingAvg":{"gte":4}}}""");
        filters.Should().Contain("""{"term":{"inStock":true}}""");
        filters.Should().Contain("""{"terms":{"attributes.ram":["16","32"]}}""");
    }

    [Fact]
    public void F04_AC3_EachFacetIgnoresItsOwnFilterButHonoursTheOthers()
    {
        var q = new ProductSearchQuery(Brands: ["Apple"], MinPrice: 500);

        var aggs = Build(q)["aggs"]!;

        // The brand facet still counts every brand, but only inside the chosen price range.
        Json(aggs["brands"]!["filter"]).Should().Be("""{"range":{"minPrice":{"gte":500}}}""");
        aggs["brands"]!["aggs"]!["values"]!["terms"]!["field"]!.GetValue<string>().Should().Be("brand");
        // The price facet honours the chosen brand.
        Json(aggs["price"]!["filter"]).Should().Be("""{"terms":{"brand":["Apple"]}}""");
        aggs["price"]!["aggs"]!["values"]!["histogram"]!["interval"]!.GetValue<decimal>().Should().Be(100m);
        // The rating facet honours both.
        Json(aggs["rating"]!["filter"]).Should().Contain("brand").And.Contain("minPrice");
    }

    [Fact]
    public void NoFilters_FacetsCoverTheWholeResult_AndThereIsNoPostFilter()
    {
        var body = Build(new ProductSearchQuery());

        Json(body["aggs"]!["brands"]!["filter"]).Should().Be("""{"match_all":{}}""");
        body["post_filter"].Should().BeNull();
    }

    [Theory]
    [InlineData(SearchSort.PriceAsc, """[{"minPrice":{"order":"asc","missing":"_last"}},{"id":"asc"}]""")]
    [InlineData(SearchSort.PriceDesc, """[{"minPrice":{"order":"desc","missing":"_last"}},{"id":"asc"}]""")]
    [InlineData(SearchSort.Newest, """[{"publishedAt":{"order":"desc"}},{"id":"asc"}]""")]
    [InlineData(SearchSort.TopRated, """[{"ratingAvg":{"order":"desc"}},{"ratingCount":{"order":"desc"}},{"id":"asc"}]""")]
    [InlineData(SearchSort.BestSelling, """[{"soldCount":{"order":"desc"}},{"id":"asc"}]""")]
    public void Sort_MapsToFieldsWithAStableTieBreak(SearchSort sort, string expected) =>
        Json(Build(new ProductSearchQuery(Sort: sort))["sort"]).Should().Be(expected);

    [Fact]
    public void RelevanceSort_ScoresFirst_ButFallsBackToNewestWithoutText()
    {
        Json(Build(new ProductSearchQuery(Q: "x", Sort: SearchSort.Relevance))["sort"])
            .Should().Be("""["_score",{"publishedAt":{"order":"desc"}},{"id":"asc"}]""");
        Json(Build(new ProductSearchQuery(Sort: SearchSort.Relevance))["sort"])
            .Should().Be("""[{"publishedAt":{"order":"desc"}},{"id":"asc"}]""");
    }

    [Fact]
    public void Autocomplete_PrefixMatchesNamesAndSummarisesBrandsAndCategories()
    {
        var body = ProductSearchQueryBuilder.Autocomplete("mac");

        body["size"]!.GetValue<int>().Should().Be(5);
        var should = Json(body["query"]!["bool"]!["should"]);
        should.Should().Contain("name.ac").And.Contain("match_bool_prefix");
        body["aggs"]!["brands"]!["terms"]!["size"]!.GetValue<int>().Should().Be(3);
        body["aggs"]!["categories"]!["terms"]!["field"]!.GetValue<string>().Should().Be("categoryPath");
    }

    [Fact]
    public void DidYouMean_AsksThePhraseSuggesterAboutTheName()
    {
        var body = ProductSearchQueryBuilder.DidYouMean("mcbook");

        body["size"]!.GetValue<int>().Should().Be(0);
        body["suggest"]!["did_you_mean"]!["text"]!.GetValue<string>().Should().Be("mcbook");
        body["suggest"]!["did_you_mean"]!["phrase"]!["field"]!.GetValue<string>().Should().Be("name");
    }

    [Fact]
    public void Facet_CountsTheAttribute_WithEveryFilterButItsOwn()
    {
        var body = Build(new ProductSearchQuery(
            Brands: ["Apple"], Attributes: new Dictionary<string, IReadOnlyList<string>> { ["ram"] = ["16"] }, Facets: ["ram", "ram"]));

        var facet = body["aggs"]!["attr.ram"]!;
        Json(facet["aggs"]!["values"]).Should().Be("""{"terms":{"field":"attributes.ram","size":20}}""");
        Json(facet["filter"]).Should().Be("""{"terms":{"brand":["Apple"]}}""");
    }
}
