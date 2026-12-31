using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Consumers;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Search.Application.Products;
using Search.Application.Search;
using Search.Infrastructure.Indexing;
using Search.Infrastructure.Messaging;
using Search.Infrastructure.Querying;

namespace Search.Infrastructure;

public static class DependencyInjection
{
    public const string ConsumerName = "search";

    public static IServiceCollection AddSearchInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<ElasticsearchOptions>().Bind(config.GetSection(ElasticsearchOptions.Section))
            .Validate(o => Uri.TryCreate(o.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https",
                "Elasticsearch:Url must be an absolute http(s) URL.")
            .Validate(o => o.RequestTimeoutSeconds > 0 && o.DeleteRetentionMinutes > 0 && o.BootstrapRetrySeconds > 0
                && o.BootstrapCheckSeconds > 0, "The Elasticsearch timeouts and intervals must be positive.")
            .ValidateOnStart();

        services.AddOptions<SearchOptions>().Bind(config.GetSection(SearchOptions.Section))
            .Validate(o => o.PriceBucketSize > 0 && o.MaxPageSize > 0 && o.MaxResultWindow > 0 && !string.IsNullOrWhiteSpace(o.Currency),
                "The Search options must be positive and the currency set.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<ElasticsearchOptions>>().Value;
            return new ElasticsearchClient(new ElasticsearchClientSettings(
                    new SingleNodePool(new Uri(o.Url)), new HttpRequestInvoker(ElasticsearchHttpHandler.UseDefaultConnect))
                .RequestTimeout(TimeSpan.FromSeconds(o.RequestTimeoutSeconds)));
        });
        services.AddSingleton<IndexReadiness>();
        services.AddSingleton<ProductIndexInitializer>();
        services.AddSingleton<IProductIndex, ElasticsearchProductIndex>();
        services.AddSingleton<IStockSource, Stock.GrpcStockSource>();
        services.AddSingleton<Search.Application.Reindex.IIndexRebuild, ElasticsearchIndexRebuild>();
        services.AddHttpClient();
        services.AddSingleton<Search.Application.Reindex.IProductSource, Reindex.CatalogProductSource>();
        services.AddSingleton<Reindex.RedisReindexJobs>();
        services.AddSingleton<Search.Application.Reindex.IReindexJobs>(sp => sp.GetRequiredService<Reindex.RedisReindexJobs>());
        services.AddHostedService<Reindex.ReindexWorker>();
        services.AddSingleton<IProductSearcher, ElasticsearchProductSearcher>();
        services.AddSingleton<Search.Application.Popular.IPopularSearches, Popular.RedisPopularSearches>();
        services.AddHostedService<ProductIndexBootstrapper>();
        services.AddHealthChecks()
            .AddCheck<ProductIndexHealthCheck>("elasticsearch", tags: ["ready"], timeout: TimeSpan.FromSeconds(5));

        services.AddSingleton<IInboxStore, VersionedWriteInbox>();
        services.AddKafkaConsumer(config, ConsumerName, c => c
            .Subscribe(CatalogEvents.Topic)
            .Handle<ProductSnapshotEventHandler>(CatalogEvents.ProductCreated)
            .Handle<ProductSnapshotEventHandler>(CatalogEvents.ProductUpdated)
            .Handle<ProductDeletedEventHandler>(CatalogEvents.ProductDeleted)
            .Subscribe(InventoryEvents.Topic)
            .Handle<StockChangedEventHandler>(InventoryEvents.StockChanged));
        return services;
    }
}
