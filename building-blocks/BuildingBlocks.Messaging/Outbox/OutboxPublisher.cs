using System.Collections.Concurrent;
using System.Text.Json;
using BuildingBlocks.Messaging.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.Messaging.Outbox;

public sealed record OutboxCycle(int Fetched, int Published, int Failed)
{
    public static readonly OutboxCycle Empty = new(0, 0, 0);
}

/// <summary>
/// One relay cycle (docs/04 section 6). Rows of one aggregate are produced strictly one after another and stop at the first
/// failure; different aggregates are produced in parallel, so one bad row does not delay the others.
/// </summary>
public sealed class OutboxPublisher(
    IServiceScopeFactory scopes, IKafkaProducer producer, IOptions<OutboxOptions> options, TimeProvider time, MessagingMetrics metrics,
    ILogger<OutboxPublisher> logger)
{
    private const int MaxErrorLength = 1000;

    public async Task<OutboxCycle> PublishPendingAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        await using var batch = await store.LockBatchAsync(options.Value.BatchSize, time.GetUtcNow().UtcDateTime, ct);
        if (batch is null || batch.Records.Count == 0) return OutboxCycle.Empty;

        var published = new ConcurrentBag<Guid>();
        var failures = new ConcurrentBag<OutboxFailure>();
        await Task.WhenAll(batch.Records
            .GroupBy(r => (r.AggregateType, r.AggregateId))
            .Select(group => PublishInOrderAsync(group, published, failures, ct)));

        // Not cancellable: what the broker already confirmed must be recorded, even during shutdown.
        await batch.CompleteAsync(published.ToArray(), time.GetUtcNow().UtcDateTime, failures.ToArray(), CancellationToken.None);
        return new OutboxCycle(batch.Records.Count, published.Count, failures.Count);
    }

    /// <summary>Builds the Kafka message of a row: key = aggregate id, value = the envelope, tracing fields repeated as headers.</summary>
    public static KafkaMessage ToMessage(OutboxRecord row, string defaultSource)
    {
        using var headers = JsonDocument.Parse(row.Headers);
        using var data = JsonDocument.Parse(row.Payload);

        var envelope = new EventEnvelope(
            row.Id, row.EventType, Header("source") ?? defaultSource, row.OccurredAt,
            Header("correlationId"), Header("causationId"), Header("traceparent"), data.RootElement);

        var kafkaHeaders = new Dictionary<string, string>
        {
            [MessageHeaders.Id] = row.Id.ToString(),
            [MessageHeaders.Type] = row.EventType,
            [MessageHeaders.Source] = envelope.Source,
        };
        if (envelope.CorrelationId is { } correlation) kafkaHeaders[MessageHeaders.CorrelationId] = correlation;
        if (envelope.CausationId is { } causation) kafkaHeaders[MessageHeaders.CausationId] = causation;
        if (envelope.Traceparent is { } traceparent) kafkaHeaders[MessageHeaders.Traceparent] = traceparent;

        return new KafkaMessage(row.Topic, row.AggregateId, envelope.Serialize(), kafkaHeaders);

        string? Header(string name) =>
            headers.RootElement.ValueKind == JsonValueKind.Object && headers.RootElement.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private async Task PublishInOrderAsync(
        IEnumerable<OutboxRecord> rows, ConcurrentBag<Guid> published, ConcurrentBag<OutboxFailure> failures, CancellationToken ct)
    {
        await Task.Yield();
        foreach (var row in rows)
        {
            if (ct.IsCancellationRequested) return;
            var started = time.GetTimestamp();
            try
            {
                await producer.ProduceAsync(ToMessage(row, options.Value.Source), ct);
                metrics.PublishSucceeded(time.GetElapsedTime(started));
                published.Add(row.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                metrics.PublishFailed(time.GetElapsedTime(started));
                var attempts = row.Attempts + 1;
                var error = $"{ex.GetType().Name}: {ex.Message}";
                if (error.Length > MaxErrorLength) error = error[..MaxErrorLength];
                failures.Add(new OutboxFailure(row.Id, error, time.GetUtcNow().UtcDateTime + options.Value.BackoffFor(attempts)));
                // Ids and the broker's reason only: payloads can carry secrets (password reset tokens).
                logger.LogWarning("Publishing outbox message {MessageId} ({EventType}) to {Topic} failed, attempt {Attempt}: {Error}",
                    row.Id, row.EventType, row.Topic, attempts, error);
                return; // later events of this aggregate must not overtake the failed one
            }
        }
    }
}
