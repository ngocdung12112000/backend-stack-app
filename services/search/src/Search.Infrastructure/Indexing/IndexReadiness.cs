namespace Search.Infrastructure.Indexing;

/// <summary>
/// Opens once the index and alias exist. Writes wait for it: without the alias, a write would auto-create an index called
/// <c>products</c> with a guessed mapping, and waiting (instead of failing) keeps events out of the DLQ while Elasticsearch starts.
/// </summary>
public sealed class IndexReadiness
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsReady => _ready.Task.IsCompleted;

    public void MarkReady() => _ready.TrySetResult();

    public Task WaitAsync(CancellationToken ct) => _ready.Task.WaitAsync(ct);
}
