using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Search.Infrastructure.Indexing;

/// <summary>Runs <see cref="ProductIndexInitializer"/> in the background: start-up never depends on Elasticsearch.</summary>
public sealed class ProductIndexBootstrapper(
    ProductIndexInitializer initializer, IndexReadiness readiness, IOptions<ElasticsearchOptions> options, TimeProvider time,
    ILogger<ProductIndexBootstrapper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = options.Value.BootstrapCheckSeconds;
            try
            {
                await initializer.EnsureAsync(stoppingToken);
                readiness.MarkReady();
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                delay = options.Value.BootstrapRetrySeconds;
                logger.LogWarning("The search index is not set up yet, retrying in {Seconds}s: {Reason} Cause: {Cause}",
                    delay, ex.Message, ex.GetBaseException().ToString());
            }

            await Task.Delay(TimeSpan.FromSeconds(delay), time, stoppingToken);
        }
    }
}
