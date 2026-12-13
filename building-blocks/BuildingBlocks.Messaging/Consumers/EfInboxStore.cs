using System.Data;
using Microsoft.EntityFrameworkCore;

namespace BuildingBlocks.Messaging.Consumers;

/// <summary>
/// MySQL inbox over the service's scoped <typeparamref name="TContext"/> (table <c>inbox_messages</c>, docs/03 section 2.7).
/// The insert comes first: a concurrent delivery of the same message waits on the primary key until this transaction ends.
/// </summary>
public sealed class EfInboxStore<TContext>(TContext db, TimeProvider time) : IInboxStore where TContext : DbContext
{
    public async Task<bool> ExecuteOnceAsync(Guid messageId, string consumer, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var inserted = await db.Database.ExecuteSqlRawAsync(
            "INSERT IGNORE INTO inbox_messages (message_id, consumer, processed_at) VALUES ({0}, {1}, {2})",
            [messageId, consumer, time.GetUtcNow().UtcDateTime], ct);
        if (inserted == 0) return false;

        await work(ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
