using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace BuildingBlocks.Messaging.Outbox;

/// <summary>
/// MySQL 8 outbox over a service's own <typeparamref name="TContext"/>. Expects the table <c>outbox_messages</c>
/// (docs/03 section 2.7 plus <c>next_attempt_at DATETIME(6) NULL</c>).
/// <para>
/// Only one relay per schema works at a time (named lock <c>GET_LOCK</c>): <c>SKIP LOCKED</c> alone would let a second replica take a
/// later event of an aggregate while an earlier one is still in flight. The transaction is READ COMMITTED so that holding the batch
/// takes no gap locks and never blocks requests that insert new rows, even while the broker is slow or down.
/// </para>
/// </summary>
public sealed class EfMySqlOutboxStore<TContext>(TContext db) : IOutboxStore where TContext : DbContext
{
    private const string LockName = "CONCAT(DATABASE(), ':outbox-relay')";

    private const string SelectBatch = """
        SELECT o.id, o.aggregate_type, o.aggregate_id, o.topic, o.event_type, o.payload, o.headers, o.occurred_at, o.attempts
        FROM outbox_messages o
        WHERE o.processed_at IS NULL
          AND NOT EXISTS (SELECT 1 FROM outbox_messages b
                          WHERE b.processed_at IS NULL AND b.next_attempt_at > @p0
                            AND b.aggregate_type = o.aggregate_type AND b.aggregate_id = o.aggregate_id)
        ORDER BY o.occurred_at, o.id
        LIMIT @p1
        FOR UPDATE SKIP LOCKED
        """;

    public async Task<IOutboxBatch?> LockBatchAsync(int batchSize, DateTime now, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var locked = false;
        IDbContextTransaction? transaction = null;
        try
        {
            await using (var acquire = Command($"SELECT GET_LOCK({LockName}, 0)", null))
                locked = Convert.ToInt64(await acquire.ExecuteScalarAsync(ct) ?? 0L) == 1;

            if (!locked)
            {
                await db.Database.CloseConnectionAsync();
                return null;
            }

            transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var records = new List<OutboxRecord>();
            await using (var select = Command(SelectBatch, transaction, now, batchSize))
            await using (var reader = await select.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    records.Add(new OutboxRecord(
                        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                        reader.GetString(5), reader.GetString(6), DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                        reader.GetInt32(8)));
                }
            }

            return new Batch(this, transaction, records);
        }
        catch
        {
            await ReleaseAsync(transaction, locked);
            throw;
        }
    }

    public async Task<long> CountPendingAsync(CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = Command("SELECT COUNT(*) FROM outbox_messages WHERE processed_at IS NULL", null);
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public async Task<int> DeleteProcessedAsync(DateTime processedBefore, int limit, CancellationToken ct)
    {
        // READ COMMITTED for the same reason as the batch: no gap locks next to the unprocessed rows.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var deleted = await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM outbox_messages WHERE processed_at IS NOT NULL AND processed_at < {0} LIMIT {1}",
            [processedBefore, limit], ct);
        await transaction.CommitAsync(ct);
        return deleted;
    }

    private DbCommand Command(string sql, IDbContextTransaction? transaction, params object[] values)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction?.GetDbTransaction();
        for (var i = 0; i < values.Length; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"@p{i}";
            parameter.Value = values[i];
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private async Task ReleaseAsync(IDbContextTransaction? transaction, bool locked)
    {
        try
        {
            if (transaction is not null) await transaction.DisposeAsync(); // rolls back when not committed
            if (locked)
            {
                await using var release = Command($"SELECT RELEASE_LOCK({LockName})", null);
                await release.ExecuteScalarAsync();
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // The connection is gone; MySQL drops the named lock and the transaction with it. Do not hide the original error.
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private sealed class Batch(EfMySqlOutboxStore<TContext> store, IDbContextTransaction transaction, IReadOnlyList<OutboxRecord> records)
        : IOutboxBatch
    {
        public IReadOnlyList<OutboxRecord> Records => records;

        public async Task CompleteAsync(
            IReadOnlyCollection<Guid> published, DateTime processedAt, IReadOnlyCollection<OutboxFailure> failures, CancellationToken ct)
        {
            if (published.Count > 0)
            {
                var ids = published.ToArray();
                var placeholders = string.Join(",", ids.Select((_, i) => $"@p{i + 1}"));
                await using var update = store.Command(
                    "UPDATE outbox_messages SET processed_at = @p0, next_attempt_at = NULL, last_error = NULL " +
                    $"WHERE id IN ({placeholders}) AND processed_at IS NULL",
                    transaction, [processedAt, .. ids.Cast<object>()]);
                await update.ExecuteNonQueryAsync(ct);
            }

            foreach (var failure in failures)
            {
                await using var update = store.Command(
                    "UPDATE outbox_messages SET attempts = attempts + 1, last_error = @p0, next_attempt_at = @p1 WHERE id = @p2",
                    transaction, failure.Error, failure.NextAttemptAt, failure.Id);
                await update.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }

        public async ValueTask DisposeAsync() => await store.ReleaseAsync(transaction, locked: true);
    }
}
