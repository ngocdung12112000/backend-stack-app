using BuildingBlocks.Messaging.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.Messaging.Outbox;

/// <summary>Publishes pending outbox rows every <see cref="OutboxOptions.PollIntervalMs"/>. Never takes the host down.</summary>
public sealed class OutboxRelay(
    OutboxPublisher publisher, IOptions<OutboxOptions> options, IOptions<KafkaOptions> kafka, TimeProvider time, ILogger<OutboxRelay> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // never delay host start-up
        if (!kafka.Value.IsConfigured)
        {
            logger.LogWarning("Kafka:BootstrapServers is not configured; the outbox relay is off and rows accumulate");
            return;
        }

        var errors = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                TimeSpan delay;
                try
                {
                    var cycle = await publisher.PublishPendingAsync(stoppingToken);
                    errors = 0;
                    if (cycle.Fetched == options.Value.BatchSize && cycle.Published > 0) continue; // backlog: drain without waiting
                    delay = TimeSpan.FromMilliseconds(options.Value.PollIntervalMs);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Database unreachable or not migrated yet.
                    delay = options.Value.BackoffFor(++errors);
                    logger.LogWarning(ex, "Outbox relay cycle failed; next try in {Delay}", delay);
                }

                await Task.Delay(delay, time, stoppingToken);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}

/// <summary>Keeps the pending gauge fresh and deletes old processed rows. Runs even when Kafka is not configured.</summary>
public sealed class OutboxMaintenance(
    IServiceScopeFactory scopes, IOptions<OutboxOptions> options, TimeProvider time, MessagingMetrics metrics, ILogger<OutboxMaintenance> logger)
    : BackgroundService
{
    private const int DeleteChunk = 1000;

    public async Task<long> RefreshPendingAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var pending = await scope.ServiceProvider.GetRequiredService<IOutboxStore>().CountPendingAsync(ct);
        metrics.SetPending(pending);
        return pending;
    }

    public async Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = time.GetUtcNow().UtcDateTime.AddDays(-options.Value.RetentionDays);
        var total = 0;
        int deleted;
        do
        {
            await using var scope = scopes.CreateAsyncScope();
            deleted = await scope.ServiceProvider.GetRequiredService<IOutboxStore>().DeleteProcessedAsync(cutoff, DeleteChunk, ct);
            total += deleted;
        }
        while (deleted == DeleteChunk);

        if (total > 0) logger.LogInformation("Deleted {Count} processed outbox rows older than {Days} days", total, options.Value.RetentionDays);
        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        DateTimeOffset nextCleanup = default;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                try
                {
                    await RefreshPendingAsync(stoppingToken);
                    if (time.GetUtcNow() >= nextCleanup)
                    {
                        await CleanupAsync(stoppingToken);
                        nextCleanup = time.GetUtcNow().AddMinutes(options.Value.CleanupIntervalMinutes);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    metrics.SetPending(null);
                    logger.LogWarning(ex, "Outbox maintenance failed");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(options.Value.PendingCountIntervalMs), time, stoppingToken);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
