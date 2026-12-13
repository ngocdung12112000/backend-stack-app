using System.Text.Json;
using Catalog.Application.Events;
using Catalog.Domain;

namespace Catalog.Tests;

public class ProductEventsTests
{
    private const string Events = "catalog.product-events";
    private const string Snapshot = "catalog.product-snapshot";

    private static JsonElement Data(ProductEvent e) => JsonDocument.Parse(e.Payload).RootElement;

    private static Dictionary<string, decimal> Prices(Product p) => p.Variants.ToDictionary(v => v.Sku, v => v.Price);

    private static (string Topic, string Type)[] Kinds(IEnumerable<ProductEvent> events) =>
        events.Select(e => (e.Topic, e.EventType)).ToArray();

    [Fact]
    public void Created_PublishesToBothTopics()
    {
        var p = Build.Publishable();

        var events = ProductEvents.Created(p, "USD");

        Kinds(events).Should().Equal((Events, "catalog.product-created.v1"), (Snapshot, "catalog.product-created.v1"));
        events.Should().OnlyContain(e => e.ProductId == p.Id);
    }

    [Fact]
    public void Snapshot_CarriesVersionAndStatus()
    {
        var p = Build.Publishable();
        p.Publish(Build.Now);

        var data = Data(ProductEvents.Changed(p, Prices(p), "EUR")[^1]);

        data.GetProperty("productId").GetGuid().Should().Be(p.Id);
        data.GetProperty("version").GetInt64().Should().Be(p.Version);
        data.GetProperty("status").GetString().Should().Be("published");
        data.GetProperty("currency").GetString().Should().Be("EUR");
        data.GetProperty("minPrice").GetDecimal().Should().Be(1000m);
        data.GetProperty("brand").ValueKind.Should().Be(JsonValueKind.Null);
        data.GetProperty("variants")[0].GetProperty("sku").GetString().Should().Be("MBA-1");
        data.GetProperty("variants")[0].GetProperty("isActive").GetBoolean().Should().BeTrue();
        foreach (var name in new[] { "slug", "name", "categoryIds", "categoryPath", "description", "attributes", "options",
                     "images", "tags", "rating", "createdAt", "updatedAt", "publishedAt" })
            data.TryGetProperty(name, out _).Should().BeTrue($"the snapshot needs {name}");
    }

    [Fact]
    public void F03_BR10_PriceChange_EmitsOneEventPerChangedSku()
    {
        var p = Build.Draft();
        p.SetOptions([Build.Option("Color", "a", "b", "c")], Build.Now);
        foreach (var (sku, color) in new[] { ("S-1", "a"), ("S-2", "b"), ("S-3", "c") })
            p.UpsertVariant(Build.Variant(sku, 100m, options: new() { ["Color"] = color }), Build.Now);
        var before = Prices(p);
        p.UpsertVariant(Build.Variant("S-1", 90m, options: new() { ["Color"] = "a" }), Build.Now);
        p.UpsertVariant(Build.Variant("S-3", 120m, options: new() { ["Color"] = "c" }), Build.Now);

        var events = ProductEvents.Changed(p, before, "USD");

        Kinds(events).Should().Equal(
            (Events, "catalog.product-updated.v1"),
            (Events, "catalog.product-price-changed.v1"),
            (Events, "catalog.product-price-changed.v1"),
            (Snapshot, "catalog.product-updated.v1"));
        var first = Data(events[1]);
        first.GetProperty("productId").GetGuid().Should().Be(p.Id);
        first.GetProperty("sku").GetString().Should().Be("S-1");
        first.GetProperty("oldPrice").GetDecimal().Should().Be(100m);
        first.GetProperty("newPrice").GetDecimal().Should().Be(90m);
        first.GetProperty("version").GetInt64().Should().Be(p.Version); // consumers drop stale events by version
        Data(events[2]).GetProperty("sku").GetString().Should().Be("S-3");
    }

    [Fact]
    public void NewRemovedOrSamePriceVariant_EmitsNoPriceChanged()
    {
        var p = Build.Draft();
        p.SetOptions([Build.Option("Color", "a", "b", "c")], Build.Now);
        p.UpsertVariant(Build.Variant("KEEP", 100m, options: new() { ["Color"] = "a" }), Build.Now);
        p.UpsertVariant(Build.Variant("GONE", 100m, options: new() { ["Color"] = "b" }), Build.Now);
        var before = Prices(p);
        p.UpsertVariant(Build.Variant("KEEP", 100.00m, options: new() { ["Color"] = "a" }), Build.Now);
        p.RemoveVariant("GONE", Build.Now);
        p.UpsertVariant(Build.Variant("NEW", 50m, options: new() { ["Color"] = "c" }), Build.Now);

        var events = ProductEvents.Changed(p, before, "USD");

        events.Should().NotContain(e => e.EventType == "catalog.product-price-changed.v1");
    }

    [Fact]
    public void Archive_EmitsDeletedAndArchivedSnapshot()
    {
        var p = Build.Publishable();
        p.Archive(Build.Now);

        var events = ProductEvents.Archived(p, "USD");

        Kinds(events).Should().Equal((Events, "catalog.product-deleted.v1"), (Snapshot, "catalog.product-updated.v1"));
        Data(events[0]).GetProperty("productId").GetGuid().Should().Be(p.Id);
        Data(events[0]).GetProperty("version").GetInt64().Should().Be(p.Version);
        Data(events[1]).GetProperty("status").GetString().Should().Be("archived");
    }
}
