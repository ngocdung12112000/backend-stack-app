namespace BuildingBlocks.Messaging.Consumers;

/// <summary>
/// Handles one event type. Runs inside the inbox transaction in its own DI scope: use the scoped DbContext so that the side effect
/// and the inbox row commit together. Throw <see cref="PoisonMessageException"/> for messages that can never succeed; any other
/// exception counts as transient. Retried messages can arrive after newer ones of the same key, so ignore stale state.
/// </summary>
public interface IEventHandler
{
    Task HandleAsync(EventEnvelope envelope, CancellationToken ct);
}

/// <summary>Idempotency store (docs/04 section 3.4).</summary>
public interface IInboxStore
{
    /// <summary>
    /// Runs <paramref name="work"/> and records (messageId, consumer) in one transaction. Returns false, without running it, when
    /// the pair was already recorded. Rolls back both when the work throws.
    /// </summary>
    Task<bool> ExecuteOnceAsync(Guid messageId, string consumer, Func<CancellationToken, Task> work, CancellationToken ct);
}

public sealed record InboundMessage(
    string Topic, int Partition, long Offset, string? Key, byte[]? Value, IReadOnlyDictionary<string, string> Headers);

public enum MessageOutcome
{
    Handled,
    Duplicate,
    Ignored,
    SentToRetry,
    DeadLettered,
}

public sealed class KafkaConsumerOptions
{
    /// <summary>Consumer name: the Kafka group id and the inbox key. Normally the service name.</summary>
    public string Name { get; set; } = string.Empty;

    public List<string> Topics { get; } = [];

    /// <summary>In-process retries of a transient failure (docs/04 section 3.4).</summary>
    public IReadOnlyList<TimeSpan> InProcessRetryDelays { get; set; } =
        [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2)];

    /// <summary>Delay of the <c>.retry.1m</c> topic.</summary>
    public TimeSpan RetryTopicDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How many times a message goes through the retry topic before the DLQ.</summary>
    public int RetryTopicRounds { get; set; } = 1;

    /// <summary>Event type to handler type. Other types on the same topic are skipped.</summary>
    public Dictionary<string, Type> Handlers { get; } = new(StringComparer.Ordinal);

    public string RetryGroup => Name + ".retry";

    public static string RetryTopic(string topic) => topic + ".retry.1m";

    public static string DeadLetterTopic(string topic) => topic + ".dlq";
}
