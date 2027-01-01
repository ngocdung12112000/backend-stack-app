using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.IntegrationTests;
using Cart.Application;
using Cart.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace Cart.IntegrationTests;

public sealed class FakeCatalog : ICatalogSkus
{
    public ConcurrentDictionary<string, CatalogSku> Skus { get; } = new();
    public bool Down { get; set; }

    public Task<CatalogSku?> FindAsync(string sku, CancellationToken ct) =>
        Down ? throw new CatalogUnavailableException(new TimeoutException()) : Task.FromResult(Skus.GetValueOrDefault(sku));
}

public sealed class FakeStock : IStockSource
{
    public ConcurrentDictionary<string, int> Available { get; } = new();
    public bool Down { get; set; }

    public Task<IReadOnlyDictionary<string, int>?> TryCheckAsync(IReadOnlyCollection<string> skus, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, int>?>(Down ? null : skus.ToDictionary(s => s, s => Available.GetValueOrDefault(s)));
}

public sealed class CartFixture : IAsyncLifetime
{
    public const string CatalogTopic = "catalog.product-events";

    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7-alpine").Build();
    private readonly RSA _key = RSA.Create(2048);
    private WebApplicationFactory<Program>? _app;

    public KafkaTestBroker Kafka { get; } = new();
    public FakeCatalog Catalog { get; } = new();
    public FakeStock Stock { get; } = new();
    public WebApplicationFactory<Program> App => _app!;
    public IDatabase Redis => App.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_redis.StartAsync(), Kafka.StartAsync());
        await Kafka.CreateEventTopicAsync(CatalogTopic);
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Redis:ConnectionString", _redis.GetConnectionString())
            .UseSetting("Kafka:BootstrapServers", Kafka.BootstrapServers)
            .UseSetting("Jwt:JwksUrl", "")
            .UseSetting("Jwt:PublicKeyPem", _key.ExportSubjectPublicKeyInfoPem())
            .ConfigureTestServices(s =>
            {
                s.AddSingleton<ICatalogSkus>(Catalog);
                s.AddSingleton<IStockSource>(Stock);
            }));
        _app.CreateClient().Dispose();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        await Kafka.DisposeAsync();
        await _redis.DisposeAsync();
    }

    /// <summary>A SKU that catalog sells and inventory has.</summary>
    public SkuSnapshot NewSku(decimal price = 10m, int stock = 100, bool purchasable = true, Guid? productId = null)
    {
        var item = new SkuSnapshot($"SKU-{Guid.NewGuid():N}"[..16].ToUpperInvariant(), productId ?? Guid.NewGuid(), "a-product",
            "A product", "Black", null, price, "USD", 1);
        Catalog.Skus[item.Sku] = new CatalogSku(item, purchasable);
        Stock.Available[item.Sku] = stock;
        return item;
    }

    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string NewGuestId() => string.Concat(Enumerable.Range(0, 26).Select(_ => Crockford[Random.Shared.Next(32)]));

    public HttpClient Guest(string? cartId = null)
    {
        var client = App.CreateClient();
        client.DefaultRequestHeaders.Add("X-Cart-Id", cartId ?? NewGuestId());
        return client;
    }

    public HttpClient User(Guid userId)
    {
        var client = App.CreateClient();
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "stackshop-identity",
            Audience = "stackshop-api",
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddMinutes(15),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object> { ["sub"] = userId.ToString(), ["jti"] = Guid.NewGuid().ToString() },
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public Task PublishAsync(string type, Guid productId, object data)
    {
        var envelope = new EventEnvelope(Guid.NewGuid(), type, "catalog", DateTime.UtcNow, null, null, null,
            JsonSerializer.SerializeToElement(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return Kafka.PublishAsync(CatalogTopic, productId.ToString(), Encoding.UTF8.GetString(envelope.Serialize()));
    }
}

[CollectionDefinition(Name)]
public sealed class CartCollection : ICollectionFixture<CartFixture>
{
    public const string Name = "cart";
}
