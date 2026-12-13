using BuildingBlocks.Messaging.Outbox;
using MongoDB.Driver;

namespace BuildingBlocks.Messaging.Mongo;

/// <summary>
/// MongoDB side of the shared outbox relay. Only one relay per database works at a time: it holds a lease document, renewed
/// while a batch is in flight and taken over once it expires (a relay that died). Without that, a second replica could
/// publish a later event of an aggregate while an earlier one is still in flight.
/// </summary>
public sealed class MongoOutboxStore(IMongoDatabase database, TimeProvider time, TimeSpan? leaseDuration = null) : IOutboxStore
{
    private static readonly FilterDefinitionBuilder<MongoOutboxDocument> Filter = Builders<MongoOutboxDocument>.Filter;
    private static readonly UpdateDefinitionBuilder<MongoOutboxDocument> Update = Builders<MongoOutboxDocument>.Update;

    private readonly TimeSpan _lease = leaseDuration ?? TimeSpan.FromSeconds(60);
    private readonly TimeProvider _time = time;
    private readonly string _owner = Guid.NewGuid().ToString("N");

    private IMongoCollection<MongoOutboxDocument> Messages =>
        database.GetCollection<MongoOutboxDocument>(MongoOutboxDocument.Collection);

    private IMongoCollection<MongoOutboxLease> Leases =>
        database.GetCollection<MongoOutboxLease>(MongoOutboxLease.Collection);

    public async Task<IOutboxBatch?> LockBatchAsync(int batchSize, DateTime now, CancellationToken ct)
    {
        if (!await TryAcquireAsync(ct)) return null;
        try
        {
            var unprocessed = Filter.Eq(x => x.ProcessedAt, null);
            var waiting = await Messages.Find(unprocessed & Filter.Gt(x => x.NextAttemptAt, now))
                .Project(x => new { x.AggregateType, x.AggregateId })
                .ToListAsync(ct);

            var due = unprocessed;
            if (waiting.Count > 0)
                due &= Filter.Not(Filter.Or(waiting.Distinct().Select(a =>
                    Filter.Eq(x => x.AggregateType, a.AggregateType) & Filter.Eq(x => x.AggregateId, a.AggregateId))));

            var documents = await Messages.Find(due)
                .Sort(Builders<MongoOutboxDocument>.Sort.Ascending(x => x.OccurredTicks).Ascending(x => x.Id))
                .Limit(batchSize)
                .ToListAsync(ct);

            var records = documents.Select(d => new OutboxRecord(
                Guid.Parse(d.Id), d.AggregateType, d.AggregateId, d.Topic, d.EventType, d.Payload, d.Headers,
                DateTime.SpecifyKind(d.OccurredAt, DateTimeKind.Utc), d.Attempts)).ToList();
            return new Batch(this, records);
        }
        catch
        {
            await ReleaseAsync();
            throw;
        }
    }

    public Task<long> CountPendingAsync(CancellationToken ct) =>
        Messages.CountDocumentsAsync(Filter.Eq(x => x.ProcessedAt, null), cancellationToken: ct);

    public async Task<int> DeleteProcessedAsync(DateTime processedBefore, int limit, CancellationToken ct)
    {
        var ids = await Messages.Find(Filter.Lt(x => x.ProcessedAt, processedBefore))
            .Limit(limit)
            .Project(x => x.Id)
            .ToListAsync(ct);
        if (ids.Count == 0) return 0;

        var result = await Messages.DeleteManyAsync(Filter.In(x => x.Id, ids), ct);
        return (int)result.DeletedCount;
    }

    private async Task<bool> TryAcquireAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var expired = Builders<MongoOutboxLease>.Filter.Eq(x => x.Id, MongoOutboxLease.RelayId)
                      & Builders<MongoOutboxLease>.Filter.Lte(x => x.ExpiresAt, now);
        var take = Builders<MongoOutboxLease>.Update.Set(x => x.Owner, _owner).Set(x => x.ExpiresAt, now + _lease);
        try
        {
            // While another relay holds the lease the filter matches nothing, and the upsert collides on _id.
            await Leases.UpdateOneAsync(expired, take, new UpdateOptions { IsUpsert = true }, ct);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    private Task RenewAsync(CancellationToken ct) =>
        Leases.UpdateOneAsync(
            x => x.Id == MongoOutboxLease.RelayId && x.Owner == _owner,
            Builders<MongoOutboxLease>.Update.Set(x => x.ExpiresAt, _time.GetUtcNow().UtcDateTime + _lease),
            cancellationToken: ct);

    private async Task ReleaseAsync()
    {
        try
        {
            await Leases.DeleteOneAsync(x => x.Id == MongoOutboxLease.RelayId && x.Owner == _owner);
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException)
        {
            // The lease expires by itself. Do not hide the original error.
        }
    }

    private sealed class Batch : IOutboxBatch
    {
        private readonly MongoOutboxStore _store;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _renewal;

        public Batch(MongoOutboxStore store, IReadOnlyList<OutboxRecord> records)
        {
            _store = store;
            Records = records;
            _renewal = KeepLeaseAsync(_stop.Token);
        }

        public IReadOnlyList<OutboxRecord> Records { get; }

        public async Task CompleteAsync(
            IReadOnlyCollection<Guid> published, DateTime processedAt, IReadOnlyCollection<OutboxFailure> failures, CancellationToken ct)
        {
            // No transaction needed: a crash between these writes only publishes a row again, and consumers dedupe.
            if (published.Count > 0)
            {
                var ids = published.Select(id => id.ToString()).ToList();
                await _store.Messages.UpdateManyAsync(
                    Filter.In(x => x.Id, ids) & Filter.Eq(x => x.ProcessedAt, null),
                    Update.Set(x => x.ProcessedAt, processedAt).Set(x => x.NextAttemptAt, null).Set(x => x.LastError, null),
                    cancellationToken: ct);
            }

            foreach (var failure in failures)
            {
                var id = failure.Id.ToString();
                await _store.Messages.UpdateOneAsync(
                    x => x.Id == id,
                    Update.Inc(x => x.Attempts, 1).Set(x => x.LastError, failure.Error).Set(x => x.NextAttemptAt, failure.NextAttemptAt),
                    cancellationToken: ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _renewal;
            _stop.Dispose();
            await _store.ReleaseAsync();
        }

        private async Task KeepLeaseAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_store._lease / 3, _store._time, ct);
                    await _store.RenewAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is MongoException or TimeoutException)
                {
                    // Try again at the next beat; the lease outlives two missed ones.
                }
            }
        }
    }

}
