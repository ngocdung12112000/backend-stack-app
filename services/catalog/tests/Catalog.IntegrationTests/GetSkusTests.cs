using Grpc.Core;
using Grpc.Net.Client;
using StackShop.Contracts.Catalog;

namespace Catalog.IntegrationTests;

/// <summary>The internal gRPC lookup the cart uses when a line is added (F06 BR-03).</summary>
[Collection(CatalogCollection.Name)]
public class GetSkusTests(CatalogFactory factory)
{
    private readonly CatalogClient _admin = factory.Admin();

    private async Task<GetSkusResponse> GetSkus(params string[] skus)
    {
        using var channel = GrpcChannel.ForAddress(factory.Server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = factory.Server.CreateHandler() });
        return await new CatalogQuery.CatalogQueryClient(channel).GetSkusAsync(new GetSkusRequest { Skus = { skus } });
    }

    private static string FirstSku(System.Text.Json.JsonElement product) =>
        product.GetProperty("variants")[0].GetProperty("sku").GetString()!;

    [Fact]
    public async Task PublishedProduct_ReturnsItsCurrentData()
    {
        var product = await _admin.CreatePublished();
        var sku = FirstSku(product);

        var item = (await GetSkus(sku, "NOPE-1")).Items.Should().ContainSingle().Subject;

        item.Sku.Should().Be(sku);
        item.ProductId.Should().Be(product.GetProperty("id").GetString());
        item.Slug.Should().Be(product.GetProperty("slug").GetString());
        item.Name.Should().Be(product.GetProperty("name").GetString());
        decimal.Parse(item.Price, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(product.GetProperty("variants")[0].GetProperty("price").GetDecimal());
        item.Currency.Should().Be("USD");
        item.Version.Should().Be(product.GetProperty("version").GetInt64());
        item.Purchasable.Should().BeTrue();
    }

    [Fact]
    public async Task ArchivedProduct_IsReturnedAsNotPurchasable()
    {
        var product = await _admin.CreatePublished();
        var sku = FirstSku(product);
        await _admin.MutateOk(product, HttpMethod.Post, "/archive");

        (await GetSkus(sku)).Items.Should().ContainSingle().Which.Purchasable.Should().BeFalse();
    }

    [Fact]
    public async Task MoreThan100Skus_IsRejected()
    {
        var act = () => GetSkus([.. Enumerable.Range(0, 101).Select(i => $"SKU-{i}")]);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }
}
