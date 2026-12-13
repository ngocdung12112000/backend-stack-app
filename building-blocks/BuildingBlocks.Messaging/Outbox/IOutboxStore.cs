namespace BuildingBlocks.Messaging.Outbox;

/// <summary>One unpublished outbox row. <c>Payload</c> is the event <c>data</c> as JSON; never log it.</summary>
public sealed record OutboxRecord(
    Guid Id,
    string AggregateType,
    string AggregateId,
    string Topic,
    string EventType,
    string Payload,
    string Headers,
    DateTime OccurredAt,
    int Attempts);

public sealed record OutboxFailure(Guid Id, string Error, DateTime NextAttemptAt);

/// <summary>Storage side of the outbox, so MySQL (EF) and later MongoDB services share one relay.</summary>
public interface IOutboxStore
{
    /// <summary>
    /// Takes the relay lock and returns the oldest due rows (ordered by occurrence), skipping every aggregate that has a row waiting
    /// for its retry time. Returns null when another relay instance holds the lock.
    /// </summary>
    Task<IOutboxBatch?> LockBatchAsync(int batchSize, DateTime now, CancellationToken ct);

    Task<long> CountPendingAsync(CancellationToken ct);

    /// <summary>Deletes at most <paramref name="limit"/> rows processed before <paramref name="processedBefore"/>.</summary>
    Task<int> DeleteProcessedAsync(DateTime processedBefore, int limit, CancellationToken ct);
}

/// <summary>Rows locked by this relay. Disposing without <see cref="CompleteAsync"/> leaves them untouched.</summary>
public interface IOutboxBatch : IAsyncDisposable
{
    IReadOnlyList<OutboxRecord> Records { get; }

    /// <summary>Marks published rows processed, records failures (attempts + 1) and commits.</summary>
    Task CompleteAsync(IReadOnlyCollection<Guid> published, DateTime processedAt, IReadOnlyCollection<OutboxFailure> failures, CancellationToken ct);
}
