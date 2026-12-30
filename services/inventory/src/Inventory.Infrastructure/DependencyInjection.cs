using BuildingBlocks.Messaging;
using BuildingBlocks.Security;
using Inventory.Application;
using Inventory.Infrastructure.Messaging;
using Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Inventory.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInventoryInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var connectionString = config.GetConnectionString("Inventory");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("ConnectionStrings:Inventory is required.");

        services.AddDbContext<InventoryDb>(o => o.UseMySql(connectionString, ServerVersion));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InventoryDb>());
        services.AddScoped<IStockRepository, StockRepository>();
        services.AddScoped<IOutbox, EfOutbox>();
        services.AddMySqlOutboxRelay<InventoryDb>(config, "inventory");
        services.AddMySqlInbox<InventoryDb>();
        services.AddKafkaConsumer(config, "inventory", c => c
            .Subscribe(ProductSnapshotEventHandler.Topic)
            .Handle<ProductSnapshotEventHandler>(ProductSnapshotEventHandler.ProductCreated)
            .Handle<ProductSnapshotEventHandler>(ProductSnapshotEventHandler.ProductUpdated));

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient();
        services.AddSingleton<ICatalogSource, CatalogSource>();
        services.AddJtiBlacklist(config); // also registers the shared Redis connection
        services.AddSingleton<IAvailabilityCache, RedisAvailabilityCache>();

        services.AddHealthChecks()
            .AddCheck<MySqlReadinessCheck>("mysql", tags: ["ready"])
            .AddCheck<RedisReadinessCheck>("redis", tags: ["ready"]);
        return services;
    }

    // Pinned (not auto-detected) so startup never needs a database connection and the model is stable for migrations.
    internal static readonly ServerVersion ServerVersion = new MySqlServerVersion(new Version(8, 4, 0));

    /// <summary>Applies pending migrations, waiting for MySQL to accept connections (compose start-up race).</summary>
    public static async Task MigrateAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InventoryDb>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Inventory.Migrations");

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await db.Database.MigrateAsync(ct);
                logger.LogInformation("Inventory database is up to date");
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Migration attempt {Attempt} failed; retrying", attempt);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }
}

internal sealed class MySqlReadinessCheck(InventoryDb db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("MySQL is unreachable");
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

/// <summary>Lets <c>dotnet ef migrations</c> build the context without running the API.</summary>
internal sealed class InventoryDbFactory : IDesignTimeDbContextFactory<InventoryDb>
{
    public InventoryDb CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__Inventory")
                 ?? "Server=localhost;Port=3306;Database=inventory;User=inventory;Password=inventory";
        var options = new DbContextOptionsBuilder<InventoryDb>().UseMySql(cs, DependencyInjection.ServerVersion).Options;
        return new InventoryDb(options);
    }
}
