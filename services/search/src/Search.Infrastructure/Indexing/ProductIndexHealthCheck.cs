using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Search.Infrastructure.Indexing;

/// <summary>Ready means Elasticsearch answers and the <c>products</c> alias exists.</summary>
public sealed class ProductIndexHealthCheck(ProductIndexInitializer initializer, IndexReadiness readiness) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return HealthCheckResult.Unhealthy("The search index is not set up yet.");
        try
        {
            return await initializer.AliasExistsAsync(cancellationToken)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("The search index alias is missing.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Elasticsearch is not reachable.", ex);
        }
    }
}
