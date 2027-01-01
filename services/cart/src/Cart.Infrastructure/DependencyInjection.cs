using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Consumers;
using BuildingBlocks.Security;
using Cart.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Cart.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddCartInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.AddJtiBlacklist(config); // also registers the shared Redis connection
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ICartStore, RedisCartStore>();
        services.AddSingleton<ICatalogSkus, GrpcCatalogSkus>();
        services.AddSingleton<IStockSource, GrpcStockSource>();
        services.AddSingleton<IInboxStore, RedisInboxStore>();
        services.AddKafkaConsumer(config, "cart", c => c
            .Subscribe(CatalogEvents.Topic)
            .Handle<ProductUpdatedHandler>(CatalogEvents.ProductUpdated)
            .Handle<ProductDeletedHandler>(CatalogEvents.ProductDeleted));

        services.AddHealthChecks().AddCheck<RedisReadinessCheck>("redis", tags: ["ready"]);
        return services;
    }
}

internal sealed class RedisReadinessCheck(IConnectionMultiplexer redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await redis.GetDatabase().PingAsync();
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Redis is unreachable", ex);
        }
    }
}
