using Search.Application.Popular;
using Search.Application.Search;

namespace Search.Tests;

public class PopularSearchTests
{
    [Theory]
    [InlineData("  MacBook   AIR ", "macbook air")]
    [InlineData("iphone 15", "iphone 15")]
    [InlineData("", null)]
    [InlineData("a", null)]
    [InlineData("me@example.com", null)]
    [InlineData("0901234567", null)]
    [InlineData("090 123-45.67", null)]
    public void Normalize_KeepsSearchWords_AndDropsWhatLooksPersonal(string text, string? expected) =>
        PopularTerm.Normalize(text).Should().Be(expected);

    private sealed class Store : IPopularSearches
    {
        public List<string> Recorded { get; } = [];
        public Task RecordAsync(string term, CancellationToken ct) { Recorded.Add(term); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> TopAsync(int count, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Recorded);
    }

    private sealed class Searcher(long total) : IProductSearcher
    {
        public Task<ProductSearchResult> SearchAsync(ProductSearchQuery q, CancellationToken ct) =>
            Task.FromResult(new ProductSearchResult([], total, q.Page, q.PageSize, new SearchFacets([], [], []), null));

        public Task<AutocompleteResult> AutocompleteAsync(string text, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async Task<List<string>> Recorded(ProductSearchQuery query, long total = 3)
    {
        var store = new Store();
        await new SearchProductsHandler(new Searcher(total), store).Handle(new SearchProductsQuery(query), default);
        return store.Recorded;
    }

    [Fact]
    public async Task APlainSearchWithResults_IsCounted() =>
        (await Recorded(new ProductSearchQuery("MacBook", Facets: ["ram"]))).Should().Equal("macbook");

    [Fact]
    public async Task NoResults_IsNotCounted() => (await Recorded(new ProductSearchQuery("mcbok"), total: 0)).Should().BeEmpty();

    [Fact]
    public async Task RefiningOrPaging_IsNotCountedAgain()
    {
        ProductSearchQuery[] refined =
        [
            new("mac", Page: 2), new("mac", Category: "laptops"), new("mac", Brands: ["Apple"]), new("mac", MinPrice: 1),
            new("mac", MaxPrice: 9), new("mac", MinRating: 4), new("mac", InStock: true), new("mac", Sort: SearchSort.PriceAsc),
            new("mac", Attributes: new Dictionary<string, IReadOnlyList<string>> { ["ram"] = ["16"] }),
        ];

        foreach (var query in refined) (await Recorded(query)).Should().BeEmpty();
    }
}
