using System.Net.Http.Json;
using System.Text.Json;

namespace Search.IntegrationTests;

/// <summary>The public search API against real Elasticsearch, fed through Kafka like production (F04 acceptance criteria).</summary>
public sealed class SearchApiTests(SearchFixture search) : IClassFixture<SearchFixture>, IAsyncLifetime
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    private static object Snapshot(Guid id, string name, string brand, decimal price, string[] path, double rating = 0) => new
    {
        productId = id,
        slug = name.ToLowerInvariant().Replace(' ', '-'),
        name,
        status = "published",
        brand = new { id = Guid.NewGuid(), name = brand, slug = brand.ToLowerInvariant() },
        categoryIds = new[] { Guid.NewGuid() },
        categoryPath = path,
        description = "A product",
        attributes = new { ram = "16" },
        variants = new[] { new { sku = $"S-{id:N}", price, isActive = true, options = new { size = "M" } } },
        images = new[] { new { url = "https://img/1.jpg", sort = 0 } },
        tags = new[] { "t" },
        rating = new { average = rating, count = rating > 0 ? 3 : 0 },
        currency = "USD",
        version = 2,
        publishedAt = "2026-01-02T03:04:05Z",
    };

    // Fixed ids: xUnit runs InitializeAsync before every test, and republishing the same id and version changes nothing.
    private readonly Guid _shirt = new("0193f1c2-0000-7000-8000-0000000000a1"), _air = new("0193f1c2-0000-7000-8000-0000000000a2"),
        _pro = new("0193f1c2-0000-7000-8000-0000000000a3"), _think = new("0193f1c2-0000-7000-8000-0000000000a4");

    public async Task InitializeAsync()
    {
        const string type = "catalog.product-updated.v1";
        await search.PublishAsync(_shirt, type, Snapshot(_shirt, "Áo thun basic", "Acme", 10, ["men", "t-shirts"]));
        await search.PublishAsync(_air, type, Snapshot(_air, "MacBook Air", "Apple", 999, ["laptops"], 4.5));
        await search.PublishAsync(_pro, type, Snapshot(_pro, "MacBook Pro", "Apple", 1999, ["laptops"], 3.5));
        await search.PublishAsync(_think, type, Snapshot(_think, "ThinkPad X1", "Lenovo", 800, ["laptops"], 4.2));
        await SearchFixture.Eventually(async () => (await Get("/api/v1/search/products?pageSize=48")).GetProperty("total").GetInt64() >= 4,
            Settle, "all four products to be searchable");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<JsonElement> Get(string url) => await (await search.Service.GetAsync(url)).Content.ReadFromJsonAsync<JsonElement>();

    private static string[] Names(JsonElement result) => result.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task F04_AC1_AccentInsensitive_AoThunMatchesAoThun() =>
        Names(await Get("/api/v1/search/products?q=ao%20thun")).Should().Equal("Áo thun basic");

    [Fact]
    public async Task F04_AC2_Typo_McbookFindsMacBooks() =>
        Names(await Get("/api/v1/search/products?q=mcbook")).Should().BeEquivalentTo("MacBook Air", "MacBook Pro");

    [Fact]
    public async Task F04_AC3_SelectingABrand_KeepsTheOtherBrandCounts()
    {
        var result = await Get("/api/v1/search/products?category=laptops&brand=Apple");

        Names(result).Should().BeEquivalentTo("MacBook Air", "MacBook Pro");
        result.GetProperty("facets").GetProperty("brands").EnumerateArray()
            .ToDictionary(b => b.GetProperty("value").GetString()!, b => b.GetProperty("count").GetInt64())
            .Should().BeEquivalentTo(new Dictionary<string, long> { ["Apple"] = 2, ["Lenovo"] = 1 });
    }

    [Fact]
    public async Task PriceRange_FiltersHits_ButNotTheBrandFacetsOwnSelection()
    {
        var result = await Get("/api/v1/search/products?category=laptops&minPrice=900&maxPrice=1500");

        Names(result).Should().Equal("MacBook Air");
        // The brand facet honours the price range; the price facet ignores it and still shows every price.
        result.GetProperty("facets").GetProperty("brands").EnumerateArray().Select(b => b.GetProperty("value").GetString())
            .Should().Equal("Apple");
        result.GetProperty("facets").GetProperty("price").EnumerateArray().Select(b => b.GetProperty("from").GetDecimal())
            .Should().Equal(800m, 900m, 1900m);
    }

    [Fact]
    public async Task Rating_AttributesAndSorting_Work()
    {
        Names(await Get("/api/v1/search/products?category=laptops&rating=4")).Should().BeEquivalentTo("MacBook Air", "ThinkPad X1");
        Names(await Get("/api/v1/search/products?category=laptops&attr.ram=16&attr.ram=32")).Should().HaveCount(3);
        Names(await Get("/api/v1/search/products?category=laptops&attr.ram=64")).Should().BeEmpty();
        Names(await Get("/api/v1/search/products?category=laptops&sort=price_desc")).Should().Equal("MacBook Pro", "MacBook Air", "ThinkPad X1");
        Names(await Get("/api/v1/search/products?category=laptops&sort=top_rated")).Should().Equal("MacBook Air", "ThinkPad X1", "MacBook Pro");
    }

    [Fact]
    public async Task F04_AC3_AttributeFacets_CountWithoutTheirOwnSelection()
    {
        var result = await Get("/api/v1/search/products?category=laptops&attr.ram=64&facet=ram&facet=colour");

        Names(result).Should().BeEmpty();
        var facets = result.GetProperty("facets").GetProperty("attributes");
        facets.GetProperty("ram").EnumerateArray()
            .ToDictionary(v => v.GetProperty("value").GetString()!, v => v.GetProperty("count").GetInt64())
            .Should().BeEquivalentTo(new Dictionary<string, long> { ["16"] = 3 });
        facets.GetProperty("colour").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Popular_ListsQueriesThatFoundSomething()
    {
        await Get("/api/v1/search/products?q=ThinkPad");
        await Get("/api/v1/search/products?q=%20thinkpad%20");
        await Get("/api/v1/search/products?q=THINKPAD"); // more often than any other test searches anything
        await Get("/api/v1/search/products?q=macbook");
        await Get("/api/v1/search/products?q=nothingmatches");

        string?[] queries = [];
        await SearchFixture.Eventually(async () =>
        {
            queries = (await Get("/api/v1/search/popular")).GetProperty("queries").EnumerateArray().Select(q => q.GetString()).ToArray();
            return queries.Length >= 2;
        }, Settle, "the searches to be counted");

        queries.Should().StartWith("thinkpad").And.Contain("macbook").And.NotContain("nothingmatches");
    }

    [Fact]
    public async Task Paging_ReportsTotalAndSlices()
    {
        var page2 = await Get("/api/v1/search/products?category=laptops&sort=price_asc&page=2&pageSize=2");

        page2.GetProperty("total").GetInt64().Should().Be(3);
        Names(page2).Should().Equal("MacBook Pro");
    }

    [Fact]
    public async Task F04_AC5_InStockFilter_ExcludesProductsWithoutAvailableSkus()
    {
        // No stock events exist before inventory (F05), so nothing counts as in stock yet.
        (await Get("/api/v1/search/products?inStock=true")).GetProperty("total").GetInt64().Should().Be(0);
        (await Get("/api/v1/search/products?q=macbook")).GetProperty("items")[0].GetProperty("inStock").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task NoResults_OffersDidYouMean()
    {
        var result = await Get("/api/v1/search/products?q=mcbok");

        result.GetProperty("total").GetInt64().Should().Be(0);
        result.GetProperty("suggestion").GetString().Should().Be("macbook");
    }

    [Fact]
    public async Task Autocomplete_ReturnsProductsBrandsAndCategories()
    {
        var result = await Get("/api/v1/search/autocomplete?q=mac");

        result.GetProperty("products").EnumerateArray().Select(p => p.GetProperty("name").GetString())
            .Should().BeEquivalentTo("MacBook Air", "MacBook Pro");
        result.GetProperty("brands").EnumerateArray().Select(b => b.GetProperty("name").GetString()).Should().Equal("Apple");
        result.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("slug").GetString()).Should().Equal("laptops");
    }
}
