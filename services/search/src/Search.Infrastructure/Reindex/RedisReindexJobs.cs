using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Search.Application.Reindex;
using StackExchange.Redis;

namespace Search.Infrastructure.Reindex;

/// <summary>
/// Job state and the single-run lock live in Redis, so every replica sees the same job. The replica that took the lock runs the
/// job; the lock expires on its own if that replica dies, and the job then reads as failed.
/// </summary>
public sealed class RedisReindexJobs(IServiceProvider services, TimeProvider time) : IReindexJobs
{
    private const string LockKey = "search:reindex:lock";
    private static readonly TimeSpan LockTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan JobTtl = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal Channel<Guid> Queue { get; } = Channel.CreateUnbounded<Guid>();

    // Resolved on first use: connecting blocks for a moment, and start-up must not wait for Redis.
    private IDatabase Db => services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    private static string Key(Guid id) => $"search:reindex:job:{id}";

    public async Task<ReindexStart> TryStartAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var id = Guid.NewGuid();
            if (await Db.StringSetAsync(LockKey, id.ToString(), LockTtl, When.NotExists))
            {
                await SaveAsync(new ReindexJob(id, ReindexStatus.Running, 0, 0, null, Now, null));
                await Queue.Writer.WriteAsync(id, ct);
                return new ReindexStart(id, Started: true);
            }

            if (Guid.TryParse(await Db.StringGetAsync(LockKey), out var running)) return new ReindexStart(running, Started: false);
            // The lock was released between the two calls: try once more.
        }

        throw new InvalidOperationException("The reindex lock kept changing hands.");
    }

    public async Task<ReindexJob?> GetAsync(Guid id, CancellationToken ct)
    {
        var job = await ReadAsync(id);
        if (job?.Status != ReindexStatus.Running || await OwnsLockAsync(id)) return job;

        // Read again: the job may have finished and released the lock since the first read.
        job = await ReadAsync(id);
        return job?.Status == ReindexStatus.Running
            ? job with { Status = ReindexStatus.Failed, Error = "The job was interrupted. Start a new one." }
            : job;
    }

    internal async Task ProgressAsync(Guid id, long indexed, long total)
    {
        if (!await OwnsLockAsync(id)) throw new InvalidOperationException("This job no longer holds the reindex lock.");
        await Db.KeyExpireAsync(LockKey, LockTtl);
        var job = await ReadAsync(id) ?? throw new InvalidOperationException("The reindex job record is gone.");
        await SaveAsync(job with { Indexed = indexed, Total = total });
    }

    internal async Task FinishAsync(Guid id, string? error)
    {
        if (await ReadAsync(id) is { } job)
            await SaveAsync(job with { Status = error is null ? ReindexStatus.Completed : ReindexStatus.Failed, Error = error, FinishedAt = Now });

        var tx = Db.CreateTransaction();
        tx.AddCondition(Condition.StringEqual(LockKey, id.ToString()));
        _ = tx.KeyDeleteAsync(LockKey);
        await tx.ExecuteAsync();
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private async Task<bool> OwnsLockAsync(Guid id) => await Db.StringGetAsync(LockKey) == id.ToString();

    private async Task<ReindexJob?> ReadAsync(Guid id)
    {
        var value = await Db.StringGetAsync(Key(id));
        return value.HasValue ? JsonSerializer.Deserialize<ReindexJob>(value.ToString(), Json) : null;
    }

    private Task SaveAsync(ReindexJob job) => Db.StringSetAsync(Key(job.Id), JsonSerializer.Serialize(job, Json), JobTtl);
}

/// <summary>Runs the jobs this replica started, one at a time, outside any HTTP request.</summary>
public sealed class ReindexWorker(
    RedisReindexJobs jobs, IProductSource source, IIndexRebuild rebuild, Search.Application.Products.IStockSource stock,
    ILogger<ReindexWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var id in jobs.Queue.Reader.ReadAllAsync(stoppingToken))
        {
            string? error = null;
            try
            {
                await new ReindexRunner(source, rebuild, stock)
                    .RunAsync((indexed, total, _) => jobs.ProgressAsync(id, indexed, total), stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Reindex job {JobId} failed", id);
                error = ex.Message;
            }

            try
            {
                await jobs.FinishAsync(id, error);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not record the end of reindex job {JobId}; its lock will expire", id);
            }
        }
    }
}
