using System.Net.Http.Json;
using System.Text.Json;

namespace Catalog.IntegrationTests;

/// <summary>The internal export the search reindex job reads (F04 AC-6).</summary>
[Collection(CatalogCollection.Name)]
public class SnapshotExportTests(CatalogFactory factory)
{
    private const string Url = "/internal/v1/products/snapshots";

    private readonly CatalogClient _admin = factory.Admin();

    private async Task<List<JsonElement>> ExportAll(int limit)
    {
        var client = factory.CreateClient();
        var all = new List<JsonElement>();
        string? after = null;
        do
        {
            var page = await client.GetFromJsonAsync<JsonElement>($"{Url}?limit={limit}" + (after is null ? "" : $"&after={after}"));
            var items = page.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
            items.Count.Should().BeLessThanOrEqualTo(limit);
            all.AddRange(items);
            after = page.GetProperty("next").GetString();
        }
        while (after is not null);
        return all;
    }

    [Fact]
    public async Task Export_WalksEveryPublishedProductExactlyOnce()
    {
        var published = new List<Guid>();
        for (var i = 0; i < 3; i++) published.Add((await _admin.CreatePublished()).GetProperty("id").GetGuid());

        var ids = (await ExportAll(limit: 2)).Select(p => p.GetProperty("productId").GetGuid()).ToList();

        ids.Should().Contain(published);
        ids.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Export_LeavesOutDraftAndArchivedProducts()
    {
        var draft = (await _admin.CreateDraft()).GetProperty("id").GetGuid();
        var product = await _admin.CreatePublished();
        await _admin.MutateOk(product, HttpMethod.Post, "/archive");

        var ids = (await ExportAll(limit: 100)).Select(p => p.GetProperty("productId").GetGuid()).ToList();

        ids.Should().NotContain(draft);
        ids.Should().NotContain(product.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Export_ItemsHaveTheShapeOfTheProductUpdatedEvent()
    {
        var id = (await _admin.CreatePublished()).GetProperty("id").GetGuid();

        var item = (await ExportAll(limit: 100)).Single(p => p.GetProperty("productId").GetGuid() == id);

        item.GetProperty("status").GetString().Should().Be("published");
        item.GetProperty("version").GetInt64().Should().BePositive();
        item.GetProperty("variants").GetArrayLength().Should().BePositive();
        item.GetProperty("currency").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Export_FirstPageReportsTheTotal()
    {
        await _admin.CreatePublished();

        var page = await factory.CreateClient().GetFromJsonAsync<JsonElement>($"{Url}?limit=1");

        page.GetProperty("total").GetInt64().Should().Be((await ExportAll(limit: 100)).Count);
    }
}
