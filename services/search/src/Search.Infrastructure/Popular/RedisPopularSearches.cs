using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Search.Application.Popular;
using StackExchange.Redis;

namespace Search.Infrastructure.Popular;

/// <summary>One sorted set per day (<c>search:popular:{yyyyMMdd}</c>); the answer adds up the last seven.</summary>
public sealed class RedisPopularSearches(IServiceProvider services, TimeProvider time, ILogger<RedisPopularSearches> logger)
    : IPopularSearches
{
    private const int Days = 7;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(Days + 1);

    // Resolved on first use: connecting blocks for a moment, and start-up must not wait for Redis.
    private IDatabase Db => services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    private RedisKey Key(int daysAgo) => $"search:popular:{time.GetUtcNow().AddDays(-daysAgo):yyyyMMdd}";

    public async Task RecordAsync(string term, CancellationToken ct)
    {
        try
        {
            var db = Db;
            var key = Key(0);
            // Fire and forget: a search must not wait for its own statistics.
            await db.SortedSetIncrementAsync(key, term, 1, CommandFlags.FireAndForget);
            await db.KeyExpireAsync(key, Retention, CommandFlags.FireAndForget);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            logger.LogDebug(e, "A search was not counted");
        }
    }

    public async Task<IReadOnlyList<string>> TopAsync(int count, CancellationToken ct)
    {
        try
        {
            var keys = Enumerable.Range(0, Days).Select(Key).ToArray();
            var entries = await Db.SortedSetCombineWithScoresAsync(SetOperation.Union, keys);
            return entries.OrderByDescending(e => e.Score).ThenBy(e => e.Element.ToString(), StringComparer.Ordinal)
                .Take(count).Select(e => e.Element.ToString()).ToList();
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            logger.LogWarning(e, "Popular searches are unavailable");
            return [];
        }
    }
}
