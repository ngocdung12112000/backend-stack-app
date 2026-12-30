namespace Search.Application.Reindex;

public static class ReindexStatus
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

public sealed record ReindexJob(
    Guid Id, string Status, long Indexed, long Total, string? Error, DateTime StartedAt, DateTime? FinishedAt);

/// <param name="JobId">The new job, or the one that is already running.</param>
public sealed record ReindexStart(Guid JobId, bool Started);

public interface IReindexJobs
{
    /// <summary>Queues a rebuild unless one is already running, on this replica or another.</summary>
    Task<ReindexStart> TryStartAsync(CancellationToken ct);

    Task<ReindexJob?> GetAsync(Guid id, CancellationToken ct);
}
