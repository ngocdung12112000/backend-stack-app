namespace BuildingBlocks.Messaging.Outbox;

public sealed class OutboxOptions
{
    public const string Section = "Outbox";

    /// <summary>Name of the publishing service; used as the envelope <c>source</c> when a row has none.</summary>
    public string Source { get; set; } = string.Empty;

    public int PollIntervalMs { get; set; } = 500;
    public int BatchSize { get; set; } = 100;

    /// <summary>Delay after the first failed attempt of a row; doubles on every further failure.</summary>
    public int InitialBackoffMs { get; set; } = 1_000;

    public int MaxBackoffMs { get; set; } = 30_000;
    public int RetentionDays { get; set; } = 7;
    public int CleanupIntervalMinutes { get; set; } = 60;
    public int PendingCountIntervalMs { get; set; } = 5_000;

    public TimeSpan BackoffFor(int attempts) =>
        TimeSpan.FromMilliseconds(Math.Min(MaxBackoffMs, InitialBackoffMs * Math.Pow(2, Math.Clamp(attempts - 1, 0, 30))));
}
