using System.Net;
using System.Text.Json;
using Catalog.Application.Abstractions;
using Catalog.Application.Events;
using Catalog.Domain;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Catalog.IntegrationTests;

[Collection(CatalogCollection.Name)]
public class OutboxWriteTests(CatalogFactory factory)
{
    private const string Events = "catalog.product-events";
    private const string Snapshot = "catalog.product-snapshot";

    private readonly CatalogClient _admin = factory.Admin();

    private sealed record Row(string Topic, string Type, string AggregateType, JsonElement Data);

    private async Task<List<Row>> Rows(JsonElement product)
    {
        var id = product.GetProperty("id").GetGuid().ToString();
        var documents = await factory.Db.Database.GetCollection<BsonDocument>("outbox_messages")
            .Find(Builders<BsonDocument>.Filter.Eq("aggregateId", id))
            .Sort(Builders<BsonDocument>.Sort.Ascending("occurredTicks"))
            .ToListAsync();
        return documents.Select(d => new Row(d["topic"].AsString, d["eventType"].AsString, d["aggregateType"].AsString,
            JsonDocument.Parse(d["payload"].AsString).RootElement)).ToList();
    }

    private static (string, string)[] Kinds(IEnumerable<Row> rows) => rows.Select(r => (r.Topic, r.Type)).ToArray();

    [Fact]
    public async Task CreateProduct_WritesCreatedToBothTopics()
    {
        var product = await _admin.CreateDraft();

        var rows = await Rows(product);

        Kinds(rows).Should().Equal((Events, "catalog.product-created.v1"), (Snapshot, "catalog.product-created.v1"));
        rows.Should().OnlyContain(r => r.AggregateType == "product");
        rows[0].Data.GetProperty("version").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task ChangePrice_WritesUpdatedPriceChangedAndSnapshot()
    {
        var sku = "PRC-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var product = await _admin.UpsertVariant(await _admin.CreateDraft(), sku, 100m);
        var before = (await Rows(product)).Count;

        await _admin.UpsertVariant(product, sku, 80m);

        var added = (await Rows(product)).Skip(before).ToList();
        Kinds(added).Should().Equal(
            (Events, "catalog.product-updated.v1"),
            (Events, "catalog.product-price-changed.v1"),
            (Snapshot, "catalog.product-updated.v1"));
        added[1].Data.GetProperty("sku").GetString().Should().Be(sku);
        added[1].Data.GetProperty("oldPrice").GetDecimal().Should().Be(100m);
        added[1].Data.GetProperty("newPrice").GetDecimal().Should().Be(80m);
    }

    [Fact]
    public async Task Archive_WritesDeletedAndArchivedSnapshot()
    {
        var product = await _admin.CreatePublished();
        var before = (await Rows(product)).Count;

        await _admin.MutateOk(product, HttpMethod.Post, "/archive");

        var added = (await Rows(product)).Skip(before).ToList();
        Kinds(added).Should().Equal((Events, "catalog.product-deleted.v1"), (Snapshot, "catalog.product-updated.v1"));
        added[1].Data.GetProperty("status").GetString().Should().Be("archived");
    }

    [Fact]
    public async Task DuplicateSku_WritesNoRow()
    {
        // All at once, so most are rejected by the unique index inside the transaction rather than by the pre-check.
        var sku = "OBX-" + Guid.NewGuid().ToString("N")[..8];
        var products = new List<JsonElement>();
        for (var i = 0; i < 6; i++) products.Add(await _admin.CreateDraft());

        var results = await Task.WhenAll(products.Select(p =>
            _admin.Mutate(p, HttpMethod.Put, $"/variants/{sku}", new { options = new { }, price = 5m, weightG = 1, isActive = true })));

        results.Count(r => r.Response.StatusCode == HttpStatusCode.Conflict).Should().Be(5);
        for (var i = 0; i < products.Count; i++)
        {
            var expected = results[i].Response.IsSuccessStatusCode ? 4 : 2; // created (2) + updated and snapshot (2)
            (await Rows(products[i])).Should().HaveCount(expected);
        }
    }

    [Fact]
    public async Task StaleIfMatch_WritesNoRow()
    {
        var draft = await _admin.CreateDraft();
        var id = draft.GetProperty("id").GetGuid();
        var etag = $"\"{draft.GetProperty("version").GetInt64()}\"";

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            _admin.Send(HttpMethod.Put, $"/api/v1/admin/products/{id}",
                new { name = $"Racer {i}", slug = draft.GetProperty("slug").GetString(), description = "d" }, etag)));

        responses.Count(r => r.StatusCode == HttpStatusCode.PreconditionFailed).Should().Be(5);
        (await Rows(draft)).Should().HaveCount(4);
    }

    [Fact]
    public async Task BrandSaveWithoutRename_LeavesProductsAlone()
    {
        var brand = await _admin.CreateBrand();
        var brandId = brand.GetProperty("id").GetGuid();
        var product = await _admin.CreateDraft(brandId: brandId);

        var response = await _admin.Send(HttpMethod.Put, $"/api/v1/admin/brands/{brandId}",
            new { name = brand.GetProperty("name").GetString(), logoUrl = "https://img.example.com/logo.png", isActive = true },
            $"\"{brand.GetProperty("version").GetInt64()}\"");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Rows(product)).Should().HaveCount(2);
    }

    [Fact]
    public async Task DeletingABrandThatProductsUse_Returns409()
    {
        var brandId = (await _admin.CreateBrand()).GetProperty("id").GetGuid();
        await _admin.CreateDraft(brandId: brandId);

        var response = await _admin.Send(HttpMethod.Delete, $"/api/v1/admin/brands/{brandId}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CatalogClient.Code(response)).Should().Be("CATALOG_BRAND_IN_USE");
    }

    [Fact]
    public async Task LargeBrandRename_CommitsInBatches_SoALateFailureKeepsEarlierOnesAndARetryFinishes()
    {
        var products = factory.Services.GetRequiredService<IProductRepository>();
        var brand = new BrandRef { Id = Guid.NewGuid(), Name = "Before", Slug = "before" };
        for (var i = 0; i < 201; i++)
        {
            var details = new ProductDetails { Name = $"Bulk {i}", Slug = $"bulk-{brand.Id:N}-{i}", Brand = brand };
            await products.InsertAsync(Product.Create(Guid.NewGuid(), details, null, DateTime.UtcNow), [], CancellationToken.None);
        }

        var renamed = new BrandRef { Id = brand.Id, Name = "After", Slug = "after" };
        var seen = 0;
        IReadOnlyList<ProductEvent> FailOnTheLast(Product p) =>
            ++seen == 201 ? throw new InvalidOperationException("boom") : ProductEvents.Changed(p, new Dictionary<string, decimal>(), "USD");

        var rename = () => products.UpdateBrandRefAsync(renamed, DateTime.UtcNow, FailOnTheLast, CancellationToken.None);
        await rename.Should().ThrowAsync<InvalidOperationException>();

        var stored = factory.Db.Products;
        var done = Builders<Product>.Filter.Eq(p => p.Brand!.Id, brand.Id) & Builders<Product>.Filter.Eq("brand.name", "After");
        (await stored.CountDocumentsAsync(done)).Should().Be(200);

        var rest = await products.UpdateBrandRefAsync(renamed, DateTime.UtcNow,
            p => ProductEvents.Changed(p, new Dictionary<string, decimal>(), "USD"), CancellationToken.None);
        rest.Should().HaveCount(1);
        (await stored.CountDocumentsAsync(done)).Should().Be(201);
    }

    [Fact]
    public async Task BrandRename_PublishesEveryProductWithHigherVersion()
    {
        var brand = await _admin.CreateBrand();
        var brandId = brand.GetProperty("id").GetGuid();
        var products = new[] { await _admin.CreateDraft(brandId: brandId), await _admin.CreateDraft(brandId: brandId) };

        var renamed = CatalogClient.Unique("Renamed");
        var response = await _admin.Send(HttpMethod.Put, $"/api/v1/admin/brands/{brandId}",
            new { name = renamed, isActive = true }, $"\"{brand.GetProperty("version").GetInt64()}\"");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var product in products)
        {
            var added = (await Rows(product)).Skip(2).ToList();
            Kinds(added).Should().Equal((Events, "catalog.product-updated.v1"), (Snapshot, "catalog.product-updated.v1"));
            added[0].Data.GetProperty("brand").GetProperty("name").GetString().Should().Be(renamed);
            added[0].Data.GetProperty("version").GetInt64().Should().Be(product.GetProperty("version").GetInt64() + 1);
        }
    }
}
