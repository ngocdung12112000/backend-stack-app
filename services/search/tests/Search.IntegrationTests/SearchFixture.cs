using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.IntegrationTests;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Search.Application.Products;
using Testcontainers.Redis;

namespace Search.IntegrationTests;

/// <summary>Stands in for inventory: a SKU has whatever a test gave it, and nothing otherwise.</summary>
public sealed class FakeStock : IStockSource
{
    public ConcurrentDictionary<string, int> Available { get; } = new();

    public Task<IReadOnlyDictionary<string, int>> CheckAsync(IReadOnlyCollection<string> skus, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, int>>(skus.ToDictionary(s => s, s => Available.GetValueOrDefault(s)));
}

/// <summary>The search service against real Elasticsearch and Kafka containers (same images as stackshop-infra).</summary>
public sealed class SearchFixture : IAsyncLifetime
{
    public const string Topic = "catalog.product-events";
    public const string StockTopic = "inventory.stock-events";

    private readonly IContainer _elasticsearch = new ContainerBuilder()
        .WithImage("docker.elastic.co/elasticsearch/elasticsearch:8.19.26")
        .WithPortBinding(9200, true)
        .WithEnvironment("discovery.type", "single-node")
        .WithEnvironment("xpack.security.enabled", "false")
        .WithEnvironment("xpack.ml.enabled", "false")
        .WithEnvironment("cluster.routing.allocation.disk.threshold_enabled", "false")
        .WithEnvironment("ES_JAVA_OPTS", "-Xms512m -Xmx512m")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r
            .ForPort(9200).ForPath("/_cluster/health")))
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7-alpine").Build();
    private readonly KafkaTestBroker _kafka = new();
    private WebApplicationFactory<Program>? _app;

    /// <summary>Talks to Elasticsearch directly.</summary>
    public HttpClient Elasticsearch { get; private set; } = null!;

    public HttpClient Service { get; private set; } = null!;

    public KafkaTestBroker Kafka => _kafka;

    public FakeStock Stock { get; } = new();

    public IServiceProvider Services => _app!.Services;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_elasticsearch.StartAsync(), _kafka.StartAsync(), _redis.StartAsync());
        await _kafka.CreateEventTopicAsync(Topic);
        await _kafka.CreateEventTopicAsync(StockTopic);

        var url = $"http://{_elasticsearch.Hostname}:{_elasticsearch.GetMappedPublicPort(9200)}";
        Elasticsearch = new HttpClient { BaseAddress = new Uri(url) };
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Elasticsearch:Url", url)
            .UseSetting("Kafka:BootstrapServers", _kafka.BootstrapServers)
            .UseSetting("Redis:ConnectionString", _redis.GetConnectionString())
            .ConfigureTestServices(s => s.AddSingleton<IStockSource>(Stock)));
        Service = _app.CreateClient();

        await Eventually(async () => (await Service.GetAsync("/health/ready")).StatusCode == HttpStatusCode.OK,
            TimeSpan.FromSeconds(60), "the service to become ready");
    }

    public async Task DisposeAsync()
    {
        Service?.Dispose();
        Elasticsearch?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        await _kafka.DisposeAsync();
        await _redis.DisposeAsync();
        await _elasticsearch.DisposeAsync();
    }

    public static async Task Eventually(Func<Task<bool>> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out after {timeout.TotalSeconds:0}s waiting for {what}.");
            await Task.Delay(100);
        }
    }

    public Task PublishAsync(Guid key, string type, object data, Guid? messageId = null)
    {
        var envelope = new EventEnvelope(
            messageId ?? Guid.NewGuid(), type, "catalog", DateTime.UtcNow, null, null, null,
            JsonSerializer.SerializeToElement(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return _kafka.PublishAsync(Topic, key.ToString(), Encoding.UTF8.GetString(envelope.Serialize()));
    }

    public Task PublishStockChangedAsync(Guid productId, string sku)
    {
        var envelope = new EventEnvelope(
            Guid.NewGuid(), "inventory.stock-changed.v1", "inventory", DateTime.UtcNow, null, null, null,
            JsonSerializer.SerializeToElement(new { sku, productId }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return _kafka.PublishAsync(StockTopic, sku, Encoding.UTF8.GetString(envelope.Serialize()));
    }

    /// <summary>The stored document with its version, or null.</summary>
    public async Task<(long Version, JsonElement Source)?> GetAsync(Guid productId)
    {
        var response = await Elasticsearch.GetAsync($"/products/_doc/{productId}");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("_version").GetInt64(), body.GetProperty("_source").Clone());
    }

    /// <summary>Ids matching a name query, as the search API will see them (near real time, no forced refresh).</summary>
    public async Task<IReadOnlyList<string>> SearchAsync(string name)
    {
        var response = await Elasticsearch.PostAsJsonAsync("/products/_search",
            new { query = new { match = new Dictionary<string, object> { ["name"] = new { query = name, @operator = "and" } } } });
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("hits").GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("_id").GetString()!).ToList();
    }
}
