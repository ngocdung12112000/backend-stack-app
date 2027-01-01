using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cart.Domain;

namespace Cart.IntegrationTests;

[Collection(CartCollection.Name)]
public class CartApiTests(CartFixture fx)
{
    private const string Cart = "/api/v1/carts/current";
    private const string Items = Cart + "/items";

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> request)
    {
        var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await Json(response);
    }

    private static Task<JsonElement> Add(HttpClient client, SkuSnapshot item, int quantity = 1) =>
        Ok(client.PostAsJsonAsync(Items, new { sku = item.Sku, quantity }));

    private static Task<JsonElement> Get(HttpClient client, bool acknowledge = false) =>
        Ok(client.GetAsync($"{Cart}?acknowledge={acknowledge}"));

    private static List<(string Sku, int Quantity)> Lines(JsonElement cart) =>
        [.. cart.GetProperty("lines").EnumerateArray().Select(l => (l.GetProperty("sku").GetString()!, l.GetProperty("quantity").GetInt32()))];

    private static List<string> Warnings(JsonElement cart) =>
        [.. cart.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()!)];

    private static async Task Expect(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        (await Json(response)).GetProperty("code").GetString().Should().Be(code);
    }

    private static async Task<JsonElement> Eventually(Func<Task<JsonElement>> read, Func<JsonElement, bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > until) return value;
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task F06_AC1_AGuestCartPersistsFor7Days()
    {
        var id = CartFixture.NewGuestId();
        var a = fx.NewSku(price: 10m);
        var b = fx.NewSku(price: 2.5m);
        await Add(fx.Guest(id), a, 2);
        await Add(fx.Guest(id), b);

        var cart = await Get(fx.Guest(id));

        Lines(cart).Should().BeEquivalentTo([(a.Sku, 2), (b.Sku, 1)]);
        cart.GetProperty("subtotal").GetDecimal().Should().Be(22.5m);
        cart.GetProperty("itemCount").GetInt32().Should().Be(3);
        (await fx.Redis.KeyTimeToLiveAsync($"cart:{id}"))!.Value.Should().BeCloseTo(TimeSpan.FromDays(7), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task AUserCartLivesFor30Days_AndDoesNotUseTheHeader()
    {
        var userId = Guid.NewGuid();
        var client = fx.User(userId);
        var header = CartFixture.NewGuestId();
        client.DefaultRequestHeaders.Add("X-Cart-Id", header);

        await Add(client, fx.NewSku());

        (await fx.Redis.KeyTimeToLiveAsync($"cart:u-{userId:N}"))!.Value.Should().BeCloseTo(TimeSpan.FromDays(30), TimeSpan.FromMinutes(1));
        Lines(await Get(fx.Guest(header))).Should().BeEmpty();
    }

    [Fact]
    public async Task AHeaderCannotNameAUsersCart()
    {
        var userId = Guid.NewGuid();
        await Add(fx.User(userId), fx.NewSku());

        await Expect(await fx.Guest($"u-{userId:N}").GetAsync(Cart), HttpStatusCode.BadRequest, "CART_ID_INVALID");
    }

    [Fact]
    public async Task WritingWithoutACartId_IsRejected_ReadingGivesAnEmptyCart()
    {
        var anonymous = fx.App.CreateClient();

        await Expect(await anonymous.PostAsJsonAsync(Items, new { sku = fx.NewSku().Sku, quantity = 1 }),
            HttpStatusCode.BadRequest, "CART_ID_REQUIRED");
        Lines(await Get(anonymous)).Should().BeEmpty();
    }

    [Fact]
    public async Task ABadToken_IsRejected_NotTreatedAsAGuest()
    {
        var client = fx.Guest();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "not-a-token");

        await Expect(await client.GetAsync(Cart), HttpStatusCode.Unauthorized, "CART_UNAUTHORIZED");
    }

    [Fact]
    public async Task F06_AC3_TooFewInStock_Is409WithWhatIsAvailable()
    {
        var item = fx.NewSku(stock: 3);

        var response = await fx.Guest().PostAsJsonAsync(Items, new { sku = item.Sku, quantity = 5 });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await Json(response);
        problem.GetProperty("code").GetString().Should().Be("CART_INSUFFICIENT_STOCK");
        problem.GetProperty("available").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task UnknownOrUnpublishedSku_CannotBeAdded()
    {
        var hidden = fx.NewSku(purchasable: false);

        await Expect(await fx.Guest().PostAsJsonAsync(Items, new { sku = hidden.Sku, quantity = 1 }),
            HttpStatusCode.Conflict, "CART_SKU_UNAVAILABLE");
        await Expect(await fx.Guest().PostAsJsonAsync(Items, new { sku = "NO-SUCH", quantity = 1 }),
            HttpStatusCode.Conflict, "CART_SKU_UNAVAILABLE");
    }

    [Fact]
    public async Task CatalogDown_Is503()
    {
        var item = fx.NewSku();
        fx.Catalog.Down = true;
        try
        {
            await Expect(await fx.Guest().PostAsJsonAsync(Items, new { sku = item.Sku, quantity = 1 }),
                HttpStatusCode.ServiceUnavailable, "CART_CATALOG_UNAVAILABLE");
        }
        finally
        {
            fx.Catalog.Down = false;
        }
    }

    [Fact]
    public async Task InventoryDown_StillAdds_WithAWarning()
    {
        var item = fx.NewSku(stock: 0);
        fx.Stock.Down = true;
        try
        {
            var cart = await Add(fx.Guest(), item);

            Lines(cart).Should().Equal((item.Sku, 1));
            Warnings(cart).Should().Equal("STOCK_UNCHECKED");
        }
        finally
        {
            fx.Stock.Down = false;
        }
    }

    [Fact]
    public async Task ChangingAndRemovingLines()
    {
        var client = fx.Guest();
        var item = fx.NewSku();
        await Add(client, item);

        Lines(await Ok(client.PatchAsJsonAsync($"{Items}/{item.Sku}", new { quantity = 4 }))).Should().Equal((item.Sku, 4));
        await Expect(await client.PatchAsJsonAsync($"{Items}/{item.Sku}", new { quantity = 11 }), HttpStatusCode.Conflict, "CART_QUANTITY_LIMIT");
        await Expect(await client.PatchAsJsonAsync($"{Items}/OTHER", new { quantity = 1 }), HttpStatusCode.NotFound, "CART_LINE_NOT_FOUND");
        Lines(await Ok(client.DeleteAsync($"{Items}/{item.Sku}"))).Should().BeEmpty();

        await Add(client, item);
        (await client.DeleteAsync(Cart)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Lines(await Get(client)).Should().BeEmpty();
    }

    [Fact]
    public async Task ConcurrentAdds_LoseNothing()
    {
        var id = CartFixture.NewGuestId();
        var item = fx.NewSku();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Add(fx.Guest(id), item)));

        Lines(await Get(fx.Guest(id))).Should().Equal((item.Sku, 10));
    }

    [Fact]
    public async Task F06_AC2_LoginMergesTheGuestCartIntoTheUserCart()
    {
        var userId = Guid.NewGuid();
        var guestId = CartFixture.NewGuestId();
        var a = fx.NewSku();
        var b = fx.NewSku();
        await Add(fx.User(userId), a);
        await Add(fx.User(userId), b);
        await Add(fx.Guest(guestId), a, 2);

        var merged = await Ok(fx.User(userId).PostAsJsonAsync("/api/v1/carts/merge", new { guestCartId = guestId }));

        Lines(merged).Should().BeEquivalentTo([(a.Sku, 2), (b.Sku, 1)]);
        Lines(await Get(fx.Guest(guestId))).Should().BeEmpty();
        (await fx.App.CreateClient().PostAsJsonAsync("/api/v1/carts/merge", new { guestCartId = guestId }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static object Product(SkuSnapshot item, long version, decimal price, string status = "published") => new
    {
        productId = item.ProductId,
        version,
        status,
        name = item.Name,
        slug = item.Slug,
        variants = new[] { new { sku = item.Sku, price, isActive = true } },
        images = Array.Empty<object>(),
    };

    [Fact]
    public async Task F06_AC4_APriceChange_ReachesTheCart_AndAnOlderEventDoesNotUndoIt()
    {
        var client = fx.Guest();
        var item = fx.NewSku(price: 10m);
        await Add(client, item, 2);

        await fx.PublishAsync("catalog.product-updated.v1", item.ProductId, Product(item, version: 3, price: 12m));
        var cart = await Eventually(() => Get(client), c => Warnings(c).Count > 0);

        var warning = cart.GetProperty("warnings")[0];
        warning.GetProperty("code").GetString().Should().Be("PRICE_CHANGED");
        warning.GetProperty("oldPrice").GetDecimal().Should().Be(10m);
        warning.GetProperty("newPrice").GetDecimal().Should().Be(12m);
        cart.GetProperty("subtotal").GetDecimal().Should().Be(24m);

        // Shown once it is acknowledged.
        Warnings(await Get(client, acknowledge: true)).Should().Equal("PRICE_CHANGED");
        Warnings(await Get(client)).Should().BeEmpty();

        // The stale one comes first on the same partition, so the newer marker proves it was processed and ignored.
        await fx.PublishAsync("catalog.product-updated.v1", item.ProductId, Product(item, version: 2, price: 99m));
        await fx.PublishAsync("catalog.product-updated.v1", item.ProductId, Product(item, version: 4, price: 13m));
        cart = await Eventually(() => Get(client), c => c.GetProperty("subtotal").GetDecimal() == 26m);
        cart.GetProperty("warnings")[0].GetProperty("oldPrice").GetDecimal().Should().Be(12m);
    }

    [Fact]
    public async Task ADeletedProduct_IsMarkedUnavailable()
    {
        var client = fx.Guest();
        var item = fx.NewSku();
        await Add(client, item);

        await fx.PublishAsync("catalog.product-deleted.v1", item.ProductId, new { productId = item.ProductId, version = 2 });
        var cart = await Eventually(() => Get(client), c => Warnings(c).Count > 0);

        Warnings(cart).Should().Equal("UNAVAILABLE");
        cart.GetProperty("lines")[0].GetProperty("status").GetString().Should().Be("Unavailable");
        cart.GetProperty("subtotal").GetDecimal().Should().Be(0);
    }

    [Fact]
    public async Task ReadingAfterStockDropped_ReducesTheLine()
    {
        var client = fx.Guest();
        var item = fx.NewSku(stock: 5);
        await Add(client, item, 5);
        fx.Stock.Available[item.Sku] = 2;

        var cart = await Get(client);

        Lines(cart).Should().Equal((item.Sku, 2));
        Warnings(cart).Should().Equal("QUANTITY_REDUCED");
        Warnings(await Get(client)).Should().BeEmpty();
    }
}
