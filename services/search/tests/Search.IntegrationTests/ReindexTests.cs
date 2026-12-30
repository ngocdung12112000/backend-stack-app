using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Search.Application.Reindex;
using Search.Domain;

namespace Search.IntegrationTests;

/// <summary>F04 AC-6 against real Elasticsearch and Kafka. Catalog is faked, so a test can act in the middle of a rebuild.</summary>
public sealed class ReindexTests(SearchFixture search) : IClassFixture<SearchFixture>
{
    private const string Updated = "catalog.product-updated.v1";
    private const string Deleted = "catalog.product-deleted.v1";
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    private sealed class Source(Func<Task<IReadOnlyList<ProductSnapshot>>> read) : IProductSource
    {
        public async Task<SnapshotPage> GetPageAsync(Guid? after, CancellationToken ct)
        {
            var items = await read();
            return new SnapshotPage(items, null, items.Count);
        }
    }

    [Fact]
    public async Task F05_StockChange_FlipsInStock_WithoutTouchingTheVersion()
    {
        var id = await IndexedAsync(10);
        var sku = $"S-{id:N}";
        async Task<bool> InStock() => (await search.GetAsync(id))!.Value.Source.GetProperty("inStock").GetBoolean();
        (await InStock()).Should().BeFalse();

        search.Stock.Available[sku] = 3;
        await search.PublishStockChangedAsync(id, sku);
        await SearchFixture.Eventually(InStock, Settle, "the product to be in stock");
        (await search.GetAsync(id))!.Value.Version.Should().Be(2);

        // the next product event still wins, and a reindex brings the stock with it
        await search.PublishAsync(id, Updated, Event(id, 3, 11));
        await SearchFixture.Eventually(async () => (await search.GetAsync(id))!.Value.Version == 3, Settle, "version 3");
        (await InStock()).Should().BeTrue();
        await Reindex(Snapshot(id, 3, 11));
        (await InStock()).Should().BeTrue();
    }

    private static object Event(Guid id, long version, decimal price) => new
    {
        productId = id,
        slug = $"p-{id:N}",
        name = "Reindexed thing",
        status = "published",
        variants = new[] { new { sku = $"S-{id:N}", price, isActive = true } },
        version,
        publishedAt = "2026-01-02T03:04:05Z",
    };

    private static ProductSnapshot Snapshot(Guid id, long version, decimal price) =>
        JsonSerializer.SerializeToElement(Event(id, version, price)).Deserialize<ProductSnapshot>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private Task Reindex(Func<Task<IReadOnlyList<ProductSnapshot>>> read) =>
        new ReindexRunner(new Source(read), search.Services.GetRequiredService<IIndexRebuild>(), search.Stock)
            .RunAsync((_, _, _) => Task.CompletedTask, CancellationToken.None);

    private Task Reindex(params ProductSnapshot[] catalog) => Reindex(() => Task.FromResult<IReadOnlyList<ProductSnapshot>>(catalog));

    private async Task<Guid> IndexedAsync(decimal price)
    {
        var id = Guid.NewGuid();
        await search.PublishAsync(id, Updated, Event(id, 2, price));
        await SearchFixture.Eventually(async () => await search.GetAsync(id) is not null, Settle, "the product in the index");
        return id;
    }

    private async Task<string[]> Indices(string alias)
    {
        var response = await search.Elasticsearch.GetAsync($"/_alias/{alias}");
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return body.EnumerateObject().Select(p => p.Name).ToArray();
    }

    /// <summary>The stored price in a concrete index or alias, or null when there is no document.</summary>
    private async Task<decimal?> PriceIn(string index, Guid id)
    {
        var response = await search.Elasticsearch.GetAsync($"/{index}/_doc/{id}");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("_source").GetProperty("minPrice").GetDecimal();
    }

    [Fact]
    public async Task Reindex_SwapsToANewIndex_ThatHoldsWhatCatalogHolds()
    {
        var orphan = await IndexedAsync(5); // in the index, but catalog no longer has it
        var missed = Guid.NewGuid(); // in catalog, but its event never arrived
        var before = await Indices("products");

        await Reindex(Snapshot(missed, 2, 42));

        var after = await Indices("products");
        after.Should().ContainSingle().And.NotEqual(before);
        (await Indices("products-rebuild")).Should().BeEmpty();
        (await search.Elasticsearch.GetAsync($"/{before.Single()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PriceIn("products", missed)).Should().Be(42);
        (await PriceIn("products", orphan)).Should().BeNull();
    }

    [Fact]
    public async Task F04_AC6_PriceChangedDuringTheReindex_WinsOverTheCopy_AndSearchStaysUp()
    {
        var id = await IndexedAsync(200);

        await Reindex(async () =>
        {
            // The job has read the old price. Before it writes it, an admin lowers the price.
            IReadOnlyList<ProductSnapshot> stale = [Snapshot(id, 2, 200)];
            await search.PublishAsync(id, Updated, Event(id, 3, 180));
            var rebuilding = (await Indices("products-rebuild")).Single();
            await SearchFixture.Eventually(async () => await PriceIn(rebuilding, id) == 180, Settle, "the change in the new index");

            (await search.Service.GetAsync("/api/v1/search/products")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await Indices("products")).Should().NotContain(rebuilding);
            return stale;
        });

        (await PriceIn("products", id)).Should().Be(180);
    }

    [Fact]
    public async Task ProductDeletedDuringTheReindex_DoesNotComeBack()
    {
        var id = await IndexedAsync(10);
        var keep = Guid.NewGuid();

        await Reindex(async () =>
        {
            IReadOnlyList<ProductSnapshot> stale = [Snapshot(id, 2, 10), Snapshot(keep, 2, 1)];
            await search.PublishAsync(id, Deleted, new { productId = id, version = 3 });
            await SearchFixture.Eventually(async () => await search.GetAsync(id) is null, Settle, "the delete to be handled");
            return stale;
        });

        (await PriceIn("products", id)).Should().BeNull();
        (await PriceIn("products", keep)).Should().Be(1);
    }

    [Fact]
    public async Task FailedReindex_LeavesTheCurrentIndexServing()
    {
        var id = await IndexedAsync(7);
        var before = await Indices("products");

        await FluentActions.Awaiting(() => Reindex(() => throw new HttpRequestException("catalog is down")))
            .Should().ThrowAsync<HttpRequestException>();

        (await Indices("products")).Should().Equal(before);
        (await Indices("products-rebuild")).Should().BeEmpty();
        (await PriceIn("products", id)).Should().Be(7);
    }
}
