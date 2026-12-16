using System.Text.Json;
using Elastic.Clients.Elasticsearch;
using Search.Domain;
using Search.Infrastructure.Indexing;

namespace Search.Tests;

public class ProductDocumentTests
{
    [Fact]
    public void From_DenormalisesTheSnapshot()
    {
        var document = ProductDocument.From(Samples.Snapshot());

        document.Id.Should().Be(Samples.ProductId.ToString());
        document.Brand.Should().Be("Acme");
        document.CategoryPath.Should().Equal("men", "t-shirts");
        document.ImageUrl.Should().Be("https://img/1.jpg");
        document.RatingAvg.Should().Be(4.5);
        document.RatingCount.Should().Be(2);
    }

    [Fact]
    public void From_PricesAndVariants_CoverActiveVariantsOnly()
    {
        var document = ProductDocument.From(Samples.Snapshot());

        document.MinPrice.Should().Be(12.50m);
        document.MaxPrice.Should().Be(15m);
        document.Variants.Select(v => v.Sku).Should().Equal("TS-S", "TS-M");
    }

    [Fact]
    public void From_WithoutVariantsOrOptionalData_UsesDefaults()
    {
        var document = ProductDocument.From(new ProductSnapshot { ProductId = Samples.ProductId, Slug = "x", Name = "X", Version = 1 });

        document.MinPrice.Should().BeNull();
        document.MaxPrice.Should().BeNull();
        document.Brand.Should().BeNull();
        document.ImageUrl.Should().BeNull();
        document.InStock.Should().BeFalse();
        document.SoldCount.Should().Be(0);
        document.RatingCount.Should().Be(0);
    }

    /// <summary>The mapping is <c>dynamic: strict</c>: a property the mapping does not know would be rejected at run time.</summary>
    [Fact]
    public void SerializedDocument_HasExactlyTheFieldsOfTheMapping()
    {
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://localhost:9200")));
        using var stream = new MemoryStream();
        client.SourceSerializer.Serialize(ProductDocument.From(Samples.Snapshot()), stream);
        using var document = JsonDocument.Parse(stream.ToArray());
        using var index = JsonDocument.Parse(ProductsIndex.CreateBody(60));
        var mapping = index.RootElement.GetProperty("mappings").GetProperty("properties");

        Names(document.RootElement).Should().BeEquivalentTo(Names(mapping));
        Names(document.RootElement.GetProperty("variants")[0])
            .Should().BeEquivalentTo(Names(mapping.GetProperty("variants").GetProperty("properties")));

        static IEnumerable<string> Names(JsonElement element) => element.EnumerateObject().Select(p => p.Name);
    }

    [Fact]
    public void CreateBody_DefinesAliasRetentionAndSingleNodeSettings()
    {
        using var body = JsonDocument.Parse(ProductsIndex.CreateBody(90));
        var settings = body.RootElement.GetProperty("settings");

        settings.GetProperty("auto_expand_replicas").GetString().Should().Be("0-1");
        settings.GetProperty("index.gc_deletes").GetString().Should().Be("90m");
        body.RootElement.GetProperty("mappings").GetProperty("dynamic").GetString().Should().Be("strict");
        body.RootElement.GetProperty("aliases").GetProperty("products").GetProperty("is_write_index").GetBoolean().Should().BeTrue();
    }
}
