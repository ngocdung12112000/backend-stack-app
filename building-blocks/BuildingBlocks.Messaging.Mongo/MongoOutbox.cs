using System.Diagnostics;
using System.Text.Json;
using BuildingBlocks.Common;
using MongoDB.Driver;

namespace BuildingBlocks.Messaging.Mongo;

/// <summary>An event to publish. <c>Payload</c> is the event <c>data</c> as JSON; never log it.</summary>
public sealed record NewOutboxMessage(string AggregateType, string AggregateId, string Topic, string EventType, string Payload);

/// <summary>Write side of the MongoDB outbox.</summary>
public sealed class MongoOutbox(IMongoDatabase database, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private IMongoCollection<MongoOutboxDocument> Messages =>
        database.GetCollection<MongoOutboxDocument>(MongoOutboxDocument.Collection);

    /// <summary>
    /// Adds the events inside the caller's session, so they commit or roll back with the state change. They are published
    /// in the order given here.
    /// </summary>
    public Task AddAsync(IClientSessionHandle session, IReadOnlyList<NewOutboxMessage> messages, CancellationToken ct)
    {
        if (messages.Count == 0) return Task.CompletedTask;

        var now = time.GetUtcNow();
        var activity = Activity.Current;
        var headers = JsonSerializer.Serialize(new { correlationId = activity?.TraceId.ToString(), traceparent = activity?.Id }, Json);
        var documents = messages.Select((m, index) => new MongoOutboxDocument
        {
            Id = Ids.NewGuidV7(now).ToString(),
            AggregateType = m.AggregateType,
            AggregateId = m.AggregateId,
            Topic = m.Topic,
            EventType = m.EventType,
            Payload = m.Payload,
            Headers = headers,
            OccurredAt = now.UtcDateTime,
            OccurredTicks = now.UtcTicks + index,
        });
        return Messages.InsertManyAsync(session, documents, cancellationToken: ct);
    }

    /// <summary>The index behind both the relay query and the cleanup.</summary>
    public Task EnsureIndexesAsync(CancellationToken ct) =>
        Messages.Indexes.CreateOneAsync(
            new CreateIndexModel<MongoOutboxDocument>(
                Builders<MongoOutboxDocument>.IndexKeys.Ascending(x => x.ProcessedAt).Ascending(x => x.OccurredTicks),
                new CreateIndexOptions { Name = "ix_outbox_processed_occurred" }),
            cancellationToken: ct);
}
