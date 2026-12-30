using Inventory.Application;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Inventory.Infrastructure;

internal sealed class RedisAvailabilityCache(IConnectionMultiplexer redis, ILogger<RedisAvailabilityCache> logger) : IAvailabilityCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);
    private static RedisKey Key(string sku) => $"cache:inv:{sku.ToUpperInvariant()}";

    public async Task<IReadOnlyDictionary<string, int>> GetAsync(IReadOnlyCollection<string> skus, CancellationToken ct)
    {
        var found = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var list = skus.ToList();
            var values = await redis.GetDatabase().StringGetAsync(list.Select(Key).ToArray());
            for (var i = 0; i < list.Count; i++)
                if (values[i].HasValue && values[i].TryParse(out int available)) found[list[i]] = available;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Availability cache is unavailable");
        }

        return found;
    }

    public async Task SetAsync(IReadOnlyDictionary<string, int> available, CancellationToken ct)
    {
        try
        {
            var db = redis.GetDatabase();
            await Task.WhenAll(available.Select(p => db.StringSetAsync(Key(p.Key), p.Value, Ttl)));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Availability cache is unavailable");
        }
    }
}
