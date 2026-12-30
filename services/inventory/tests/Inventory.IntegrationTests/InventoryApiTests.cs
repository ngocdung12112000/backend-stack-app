using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.IntegrationTests;
using Grpc.Net.Client;
using Inventory.Application;
using Inventory.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.MySql;
using Testcontainers.Redis;

namespace Inventory.IntegrationTests;

/// <summary>Catalog's export, answering with whatever a test put in.</summary>
public sealed class FakeCatalog : ICatalogSource
{
    public List<CatalogProduct> Products { get; } = [];

    public Task<CatalogPage> GetPageAsync(Guid? after, CancellationToken ct) => Task.FromResult(new CatalogPage(Products.ToList(), null));
}

public sealed class InventoryFixture : IAsyncLifetime
{
    public const string CatalogTopic = "catalog.product-events";
    public const string StockTopic = "inventory.stock-events";

    private readonly MySqlContainer _mysql = new MySqlBuilder().WithImage("mysql:8.4").Build();
    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7-alpine").Build();
    private readonly RSA _key = RSA.Create(2048);
    private WebApplicationFactory<Program>? _app;

    public KafkaTestBroker Kafka { get; } = new();
    public FakeCatalog Catalog { get; } = new();
    public WebApplicationFactory<Program> App => _app!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_mysql.StartAsync(), _redis.StartAsync(), Kafka.StartAsync());
        await Kafka.CreateEventTopicAsync(CatalogTopic);
        await Kafka.CreateEventTopicAsync(StockTopic);
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ConnectionStrings:Inventory", _mysql.GetConnectionString())
            .UseSetting("Redis:ConnectionString", _redis.GetConnectionString())
            .UseSetting("Kafka:BootstrapServers", Kafka.BootstrapServers)
            .UseSetting("Database:MigrateOnStartup", "true")
            .UseSetting("Outbox:PollIntervalMs", "100")
            .UseSetting("Jwt:JwksUrl", "")
            .UseSetting("Jwt:PublicKeyPem", _key.ExportSubjectPublicKeyInfoPem())
            .ConfigureTestServices(s => s.AddSingleton<ICatalogSource>(Catalog)));
        _app.CreateClient().Dispose();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        await Kafka.DisposeAsync();
        await _redis.DisposeAsync();
        await _mysql.DisposeAsync();
    }

    public HttpClient Client(params string[] permissions)
    {
        var client = App.CreateClient();
        if (permissions.Length == 0) return client;
        var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()), new("email", "admin@x.test"), new("jti", Guid.NewGuid().ToString()) };
        claims.AddRange(permissions.Select(p => new Claim("perm", p)));
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "stackshop-identity",
            Audience = "stackshop-api",
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key), SecurityAlgorithms.RsaSha256),
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public HttpClient Admin() => Client("inventory:read", "inventory:write");

    public async Task<T> QueryAsync<T>(Func<InventoryDb, Task<T>> query)
    {
        using var scope = App.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<InventoryDb>());
    }
}

public class InventoryApiTests(InventoryFixture fx) : IClassFixture<InventoryFixture>
{
    private const string Base = "/api/v1/admin/inventory";

    /// <summary>A product with one new SKU, stocked through the catalog sync.</summary>
    private async Task<string> NewSkuAsync(int onHand = 0)
    {
        var sku = $"SKU-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        lock (fx.Catalog.Products)
        {
            fx.Catalog.Products.Clear();
            fx.Catalog.Products.Add(new CatalogProduct(Guid.NewGuid(), "Phone " + sku, [new CatalogVariant(sku)]));
        }

        (await fx.Admin().PostAsJsonAsync($"{Base}/sync", new { })).EnsureSuccessStatusCode();
        if (onHand > 0) (await Adjust(sku, onHand, "Restock")).EnsureSuccessStatusCode();
        return sku;
    }

    private Task<HttpResponseMessage> Adjust(string sku, int delta, string reason = "Correction") =>
        fx.Admin().PostAsJsonAsync($"{Base}/{sku}/adjust", new { delta, reason, note = "test" });

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private Task<List<string>> EventsOf(string sku) => fx.QueryAsync(db =>
        db.Outbox.Where(m => m.AggregateId == sku).OrderBy(m => m.Id).Select(m => m.EventType).ToListAsync());

    [Fact]
    public async Task F05_AC4_AdjustingBelowZero_Is409()
    {
        var sku = await NewSkuAsync(2);

        var response = await Adjust(sku, -3);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Json(response)).GetProperty("code").GetString().Should().Be("INVENTORY_BELOW_RESERVED");
    }

    [Fact]
    public async Task F05_AC5_EveryChange_IsInTheLedger_WithActorAndReason()
    {
        var sku = await NewSkuAsync(5);
        await Adjust(sku, -2, "Shrinkage");

        var detail = await Json(await fx.Admin().GetAsync($"{Base}/{sku}"));

        detail.GetProperty("warehouses")[0].GetProperty("available").GetInt32().Should().Be(3);
        var latest = detail.GetProperty("movements")[0];
        latest.GetProperty("reason").GetString().Should().Be("Shrinkage");
        latest.GetProperty("delta").GetInt32().Should().Be(-2);
        latest.GetProperty("onHandAfter").GetInt32().Should().Be(3);
        latest.GetProperty("actorName").GetString().Should().Be("admin@x.test");
        latest.GetProperty("note").GetString().Should().Be("test");
    }

    [Fact]
    public async Task F05_AC6_LowStock_IsPublishedOnce()
    {
        var sku = await NewSkuAsync(10);
        await Adjust(sku, -7);
        await Adjust(sku, -1);

        (await EventsOf(sku)).Count(t => t == "inventory.low-stock.v1").Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentAdjustments_LoseNothing()
    {
        var sku = await NewSkuAsync(1);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Adjust(sku, 1)));

        var succeeded = responses.Count(r => r.IsSuccessStatusCode);
        responses.Should().OnlyContain(r => r.IsSuccessStatusCode || r.StatusCode == HttpStatusCode.Conflict);
        var onHand = await fx.QueryAsync(db => db.StockItems.Where(i => i.Sku == sku).Select(i => i.OnHand).SingleAsync());
        onHand.Should().Be(1 + succeeded);
        succeeded.Should().Be(8);
    }

    [Fact]
    public async Task Availability_HidesTheNumber_WhenThereIsPlenty()
    {
        var plenty = await NewSkuAsync(20);
        var few = await NewSkuAsync(3);

        var lines = await Json(await fx.Client().GetAsync($"/api/v1/inventory/availability?skus={plenty},{few},NOPE"));

        lines.EnumerateArray().Select(l => l.GetProperty("status").GetString()).Should().Equal("InStock", "Low", "Out");
        lines[0].GetProperty("available").ValueKind.Should().Be(JsonValueKind.Null);
        lines[1].GetProperty("available").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task List_FindsLowStockItems_ByName()
    {
        var low = await NewSkuAsync(2);
        var fine = await NewSkuAsync(50);

        var page = await Json(await fx.Admin().GetAsync($"{Base}?status=low&pageSize=100"));

        var skus = page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("sku").GetString()).ToList();
        skus.Should().Contain(low).And.NotContain(fine);
    }

    [Fact]
    public async Task AdminEndpoints_NeedThePermission()
    {
        var sku = await NewSkuAsync();

        (await fx.Client().GetAsync(Base)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await fx.Client("inventory:read").PostAsJsonAsync($"{Base}/{sku}/adjust", new { delta = 1, reason = "Restock" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BadInput_IsAProblem()
    {
        var sku = await NewSkuAsync();

        (await Adjust(sku, 0)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Adjust("UNKNOWN", 1)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await fx.Client().GetAsync("/api/v1/inventory/availability")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task StockChanges_ReachKafka()
    {
        var sku = await NewSkuAsync(4);

        var records = await fx.Kafka.ReadAsync(InventoryFixture.StockTopic, all => all.Any(m => m.Key == sku), TimeSpan.FromSeconds(30));

        records.Where(m => m.Key == sku).Should().Contain(m => m.Value.Contains("inventory.stock-changed.v1"));
    }

    [Fact]
    public async Task CatalogProductEvents_CreateStockRows()
    {
        var sku = $"EVT-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var envelope = new EventEnvelope(Guid.NewGuid(), "catalog.product-created.v1", "catalog", DateTime.UtcNow, null, null, null,
            JsonSerializer.SerializeToElement(new { productId = Guid.NewGuid(), name = "Laptop", variants = new[] { new { sku } } }));

        await fx.Kafka.PublishAsync(InventoryFixture.CatalogTopic, "key", Encoding.UTF8.GetString(envelope.Serialize()));

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await fx.QueryAsync(db => db.StockItems.AnyAsync(i => i.Sku == sku && i.OnHand == 0)))
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the consumer should have created the row");
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Grpc_CheckStock_GivesExactNumbers()
    {
        var sku = await NewSkuAsync(12);
        using var channel = GrpcChannel.ForAddress(fx.App.Server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = fx.App.Server.CreateHandler() });
        var client = new StackShop.Contracts.Inventory.Inventory.InventoryClient(channel);

        var response = await client.CheckStockAsync(new() { Skus = { sku, "NOPE" } });

        response.Lines.Select(l => (l.Sku, l.Available)).Should().BeEquivalentTo([(sku, 12), ("NOPE", 0)]);
    }
}
