using BuildingBlocks.Messaging.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace BuildingBlocks.Messaging.Mongo;

public static class MongoOutboxExtensions
{
    /// <summary>
    /// Relays the <c>outbox_messages</c> collection of a MongoDB service to Kafka and cleans it up. Needs a registered
    /// <see cref="IMongoDatabase"/> (a replica set, for the transaction around <see cref="MongoOutbox.AddAsync"/>).
    /// The service creates the index at start-up with <see cref="MongoOutbox.EnsureIndexesAsync"/>.
    /// </summary>
    public static IServiceCollection AddMongoOutboxRelay(this IServiceCollection services, IConfiguration config, string source)
    {
        services.AddOutboxRelay(config, source);
        services.AddSingleton<MongoOutbox>();
        services.AddScoped<IOutboxStore>(sp => new MongoOutboxStore(
            sp.GetRequiredService<IMongoDatabase>(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
