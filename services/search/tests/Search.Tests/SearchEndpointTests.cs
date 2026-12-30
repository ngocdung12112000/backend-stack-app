using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Search.Application.Popular;
using Search.Application.Search;

namespace Search.Tests;

public class SearchEndpointTests
{
    private sealed class StubSearcher : IProductSearcher
    {
        public ProductSearchQuery? Last { get; private set; }
        public string? LastAutocomplete { get; private set; }
        public bool Down { get; set; }

        public Task<ProductSearchResult> SearchAsync(ProductSearchQuery query, CancellationToken ct)
        {
            if (Down) throw new SearchUnavailableException("down");
            Last = query;
            return Task.FromResult(new ProductSearchResult([], 0, query.Page, query.PageSize, new SearchFacets([], [], []), "macbook"));
        }

        public Task<AutocompleteResult> AutocompleteAsync(string text, CancellationToken ct)
        {
            LastAutocomplete = text;
            return Task.FromResult(new AutocompleteResult([], [], []));
        }
    }

    private sealed class StubPopular : IPopularSearches
    {
        public Task RecordAsync(string term, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> TopAsync(int count, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["macbook", "iphone"]);
    }

    private static (WebApplicationFactory<Program> App, StubSearcher Stub) Create()
    {
        var stub = new StubSearcher();
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Elasticsearch:Url", "http://127.0.0.1:1")
            .UseSetting("Kafka:BootstrapServers", "")
            .ConfigureServices(s => s
                .Replace(ServiceDescriptor.Singleton<IProductSearcher>(stub))
                .Replace(ServiceDescriptor.Singleton<IPopularSearches>(new StubPopular()))));
        return (app, stub);
    }

    [Fact]
    public async Task Products_BindsEveryParameter()
    {
        var (app, stub) = Create();
        await using var _ = app;
        using var client = app.CreateClient();

        var response = await client.GetAsync(
            "/api/v1/search/products?q=macbook&category=laptops&brand=Apple&brand=Dell&minPrice=500&maxPrice=2000&rating=4&inStock=true"
            + "&attr.ram=16&attr.ram=32&sort=price_asc&page=2&pageSize=12");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var q = stub.Last!;
        q.Q.Should().Be("macbook");
        q.Category.Should().Be("laptops");
        q.Brands.Should().Equal("Apple", "Dell");
        q.MinPrice.Should().Be(500m);
        q.MaxPrice.Should().Be(2000m);
        q.MinRating.Should().Be(4);
        q.InStock.Should().BeTrue();
        q.Attributes!["ram"].Should().Equal("16", "32");
        q.Sort.Should().Be(SearchSort.PriceAsc);
        (q.Page, q.PageSize).Should().Be((2, 12));
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("suggestion").GetString().Should().Be("macbook");
    }

    [Fact]
    public async Task Products_Defaults_NewestFirstPageOne()
    {
        var (app, stub) = Create();
        await using var _ = app;
        using var client = app.CreateClient();

        (await client.GetAsync("/api/v1/search/products")).StatusCode.Should().Be(HttpStatusCode.OK);

        (stub.Last!.Page, stub.Last.PageSize, stub.Last.Sort).Should().Be((1, 24, SearchSort.Relevance));
    }

    [Theory]
    [InlineData("sort=sideways", "sort")]
    [InlineData("page=0", "page")]
    [InlineData("pageSize=500", "pageSize")]
    [InlineData("page=51", "page")]
    [InlineData("minPrice=10&maxPrice=5", "minPrice")]
    [InlineData("rating=9", "rating")]
    [InlineData("attr.bad%20key=1", "attr")]
    public async Task Products_InvalidInput_Is400ProblemWithCode(string query, string field)
    {
        var (app, _) = Create();
        await using var _a = app;
        using var client = app.CreateClient();

        var response = await client.GetAsync("/api/v1/search/products?" + query);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().Should().Be("SEARCH_VALIDATION_FAILED");
        problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).Should().Contain(field);
    }

    [Fact]
    public async Task Products_ElasticsearchDown_Is503Problem()
    {
        var (app, stub) = Create();
        await using var _ = app;
        stub.Down = true;
        using var client = app.CreateClient();

        var response = await client.GetAsync("/api/v1/search/products?q=x");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("SEARCH_UNAVAILABLE");
    }

    [Fact]
    public async Task Autocomplete_NeedsTwoCharacters_AndTrims()
    {
        var (app, stub) = Create();
        await using var _ = app;
        using var client = app.CreateClient();

        (await client.GetAsync("/api/v1/search/autocomplete?q=m")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync("/api/v1/search/autocomplete")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync("/api/v1/search/autocomplete?q=%20mac%20")).StatusCode.Should().Be(HttpStatusCode.OK);

        stub.LastAutocomplete.Should().Be("mac");
    }

    [Fact]
    public async Task Swagger_DescribesThePublicRoutes()
    {
        var (app, _) = Create();
        await using var _a = app;
        using var client = app.CreateClient();

        var doc = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");

        doc.GetProperty("paths").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("/api/v1/search/products", "/api/v1/search/autocomplete", "/api/v1/search/popular",
                "/api/v1/admin/search/reindex", "/api/v1/admin/search/reindex/{jobId}");
    }

    [Fact]
    public async Task Products_BindsFacetNames()
    {
        var (app, stub) = Create();
        await using var _ = app;

        (await app.CreateClient().GetAsync("/api/v1/search/products?facet=ram&facet=storage")).StatusCode.Should().Be(HttpStatusCode.OK);

        stub.Last!.Facets.Should().Equal("ram", "storage");
    }

    [Theory]
    [InlineData("facet=a.b")]
    [InlineData("facet=a&facet=b&facet=c&facet=d&facet=e&facet=f&facet=g&facet=h&facet=i&facet=j&facet=k")]
    public async Task Products_RejectsBadFacetNames(string query)
    {
        var (app, _) = Create();
        await using var __ = app;

        var response = await app.CreateClient().GetAsync($"/api/v1/search/products?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Popular_ReturnsTheTopQueries()
    {
        var (app, _) = Create();
        await using var __ = app;

        var body = await app.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/search/popular");

        body.GetProperty("queries").EnumerateArray().Select(q => q.GetString()).Should().Equal("macbook", "iphone");
    }
}
