using BuildingBlocks.Messaging.Consumers;

namespace Search.Infrastructure.Messaging;

/// <summary>
/// Search has no database for an inbox table, and does not need one for these events: the document id is the product id and every
/// write is guarded by the product version, so handling a message again changes nothing. A handler whose side effect is not
/// version-guarded (for example a partial update) must not rely on this.
/// </summary>
public sealed class VersionedWriteInbox : IInboxStore
{
    public async Task<bool> ExecuteOnceAsync(Guid messageId, string consumer, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        await work(ct);
        return true;
    }
}
