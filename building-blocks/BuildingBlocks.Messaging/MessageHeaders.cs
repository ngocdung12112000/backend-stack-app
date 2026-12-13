namespace BuildingBlocks.Messaging;

/// <summary>Kafka header names set by the relay and by the consumer framework (retry topics and DLQs).</summary>
public static class MessageHeaders
{
    public const string Id = "id";
    public const string Type = "type";
    public const string Source = "source";
    public const string CorrelationId = "correlationId";
    public const string CausationId = "causationId";
    public const string Traceparent = "traceparent";

    /// <summary>Consumer (group) that failed. Retry topics are shared by all groups, so only this one reprocesses the copy.</summary>
    public const string Consumer = "x-consumer";

    public const string OriginalTopic = "x-original-topic";
    public const string OriginalPartition = "x-original-partition";
    public const string OriginalOffset = "x-original-offset";
    public const string RetryRound = "x-retry-round";
    public const string RetryNotBefore = "x-retry-not-before";
    public const string ErrorType = "x-error-type";
    public const string ErrorMessage = "x-error-message";
    public const string ErrorKind = "x-error-kind";
    public const string FailedAt = "x-failed-at";
}
