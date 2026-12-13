using MongoDB.Bson.Serialization.Attributes;

namespace BuildingBlocks.Messaging.Mongo;

/// <summary>
/// A row of the <c>outbox_messages</c> collection. Names and types are spelled out here so that a service's own BSON
/// conventions (for example how it stores a Guid) cannot change them.
/// </summary>
internal sealed class MongoOutboxDocument
{
    public const string Collection = "outbox_messages";

    [BsonId] public string Id { get; set; } = string.Empty;
    [BsonElement("aggregateType")] public string AggregateType { get; set; } = string.Empty;
    [BsonElement("aggregateId")] public string AggregateId { get; set; } = string.Empty;
    [BsonElement("topic")] public string Topic { get; set; } = string.Empty;
    [BsonElement("eventType")] public string EventType { get; set; } = string.Empty;
    [BsonElement("payload")] public string Payload { get; set; } = "{}";
    [BsonElement("headers")] public string Headers { get; set; } = "{}";
    [BsonElement("occurredAt")] public DateTime OccurredAt { get; set; }

    /// <summary>Publish order. A BSON date keeps only milliseconds, so rows written together need their own sequence.</summary>
    [BsonElement("occurredTicks")] public long OccurredTicks { get; set; }

    [BsonElement("processedAt")] public DateTime? ProcessedAt { get; set; }
    [BsonElement("attempts")] public int Attempts { get; set; }
    [BsonElement("lastError")] public string? LastError { get; set; }
    [BsonElement("nextAttemptAt")] public DateTime? NextAttemptAt { get; set; }
}

internal sealed class MongoOutboxLease
{
    public const string Collection = "outbox_locks";
    public const string RelayId = "outbox-relay";

    [BsonId] public string Id { get; set; } = RelayId;
    [BsonElement("owner")] public string Owner { get; set; } = string.Empty;
    [BsonElement("expiresAt")] public DateTime ExpiresAt { get; set; }
}
