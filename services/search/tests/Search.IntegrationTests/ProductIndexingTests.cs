using System.Net.Http.Json;
using System.Text.Json;

namespace Search.IntegrationTests;

public sealed class ProductIndexingTests(SearchFixture search) : IClassFixture<SearchFixture>
{
    private const string Created = "catalog.product-created.v1";
    private const string Updated = "catalog.product-updated.v1";
    private const string Deleted = "catalog.product-deleted.v1";

    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(5); // F04 AC-4 and section 6
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    private static object Snapshot(Guid id, long version, string name, string status = "published") => new
    {
        productId = id,
        slug = $"p-{id:N}",
        name,
        status,
        brand = new { id = Guid.NewGuid(), name = "Acme", slug = "acme" },
        categoryIds = new[] { Guid.NewGuid() },
        categoryPath = new[] { "men" },
        description = "A product",
        attributes = new { material = "cotton" },
        variants = new[] { new { sku = $"S-{id:N}", price = 10.5m, isActive = true, options = new { size = "M" } } },
        images = new[] { new { url = "https://img/1.jpg", sort = 0 } },
        tags = new[] { "t" },
        rating = new { average = 0, count = 0 },
        currency = "USD",
        version,
        publishedAt = "2026-01-02T03:04:05Z",
    };

    private async Task<Guid> IndexedAsync(string name, long version = 2)
    {
        var id = Guid.NewGuid();
        await search.PublishAsync(id, Updated, Snapshot(id, version, name));
        await SearchFixture.Eventually(async () => (await search.SearchAsync(name)).Contains(id.ToString()), Settle, "the product in search");
        return id;
    }

    /// <summary>
    /// Publishes an unrelated product with the same key, so to the same partition: once it is indexed, everything before it was handled.
    /// </summary>
    private async Task DrainAsync(Guid key)
    {
        var marker = Guid.NewGuid();
        await search.PublishAsync(key, Created, Snapshot(marker, 1, "marker"));
        await SearchFixture.Eventually(async () => await search.GetAsync(marker) is not null, Settle, "the marker");
    }

    [Fact]
    public async Task Bootstrap_CreatesProductsV1BehindTheAlias()
    {
        var alias = await search.Elasticsearch.GetFromJsonAsync<JsonElement>("/_alias/products");
        alias.EnumerateObject().Select(p => p.Name).Should().Equal("products-v1");

        var index = await search.Elasticsearch.GetFromJsonAsync<JsonElement>("/products-v1");
        var definition = index.GetProperty("products-v1");
        definition.GetProperty("mappings").GetProperty("dynamic").GetString().Should().Be("strict");
        var settings = definition.GetProperty("settings").GetProperty("index");
        settings.GetProperty("auto_expand_replicas").GetString().Should().Be("0-1");
        settings.GetProperty("gc_deletes").GetString().Should().Be("1440m");
    }

    [Fact]
    public async Task F04_AC1_QueryWithoutAccents_FindsTheAccentedName()
    {
        var id = await IndexedAsync("Áo thun cổ tròn");

        (await search.SearchAsync("ao thun co tron")).Should().Contain(id.ToString());
    }

    [Fact]
    public async Task F04_AC4_UnpublishedProduct_DisappearsFromSearchWithin5Seconds()
    {
        var id = await IndexedAsync("unpublishme");

        await search.PublishAsync(id, Updated, Snapshot(id, 3, "unpublishme", "draft"));

        await SearchFixture.Eventually(async () => !(await search.SearchAsync("unpublishme")).Contains(id.ToString()),
            Freshness, "the product to leave search");
    }

    [Fact]
    public async Task F04_AC4_ArchivedProduct_DisappearsFromSearchWithin5Seconds()
    {
        var id = await IndexedAsync("archiveme");

        await search.PublishAsync(id, Deleted, new { productId = id, version = 3 });

        await SearchFixture.Eventually(async () => !(await search.SearchAsync("archiveme")).Contains(id.ToString()),
            Freshness, "the product to leave search");
    }

    [Fact]
    public async Task F04_AC7_ReplayedStaleUpdate_DoesNotOverrideTheNewerDocument()
    {
        var id = await IndexedAsync("newername", version: 5);

        await search.PublishAsync(id, Updated, Snapshot(id, 4, "oldername"));
        await search.PublishAsync(id, Updated, Snapshot(id, 5, "sameversion"));
        await DrainAsync(id);

        var document = await search.GetAsync(id);
        document!.Value.Version.Should().Be(5);
        document.Value.Source.GetProperty("name").GetString().Should().Be("newername");
    }

    [Fact]
    public async Task F04_AC7_StaleUpdateAfterDelete_DoesNotBringTheProductBack()
    {
        var id = await IndexedAsync("deletedproduct", version: 5);
        await search.PublishAsync(id, Deleted, new { productId = id, version = 6 });

        await search.PublishAsync(id, Updated, Snapshot(id, 5, "deletedproduct"));
        await DrainAsync(id);

        (await search.GetAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task F04_AC7_DeleteBeforeAnyDocument_BlocksTheOlderUpsert()
    {
        var id = Guid.NewGuid();

        await search.PublishAsync(id, Deleted, new { productId = id, version = 4 });
        await search.PublishAsync(id, Updated, Snapshot(id, 3, "neverindexed"));
        await DrainAsync(id);

        (await search.GetAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task SameMessageTwice_LeavesOneDocumentAtTheSameVersion()
    {
        var id = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        await search.PublishAsync(id, Updated, Snapshot(id, 2, "duplicated"), messageId);
        await search.PublishAsync(id, Updated, Snapshot(id, 2, "duplicated"), messageId);
        await DrainAsync(id);

        (await search.GetAsync(id))!.Value.Version.Should().Be(2);
        (await search.Kafka.ReadAsync(SearchFixture.Topic + ".dlq", m => m.Any(x => x.Key == id.ToString()), TimeSpan.FromSeconds(2)))
            .Should().NotContain(m => m.Key == id.ToString());
    }

    [Fact]
    public async Task InvalidData_GoesToTheDeadLetterTopic()
    {
        var id = Guid.NewGuid();

        await search.PublishAsync(id, Updated, new { productId = id, status = "published" });

        var dead = await search.Kafka.ReadAsync(SearchFixture.Topic + ".dlq", m => m.Any(x => x.Key == id.ToString()), Settle);
        dead.Should().ContainSingle(m => m.Key == id.ToString()).Which.Headers["x-error-kind"].Should().Be("poison");
    }
}
