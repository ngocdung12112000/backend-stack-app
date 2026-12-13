using System.Collections.Concurrent;
using System.Text;
using BuildingBlocks.Messaging.Consumers;
using BuildingBlocks.Messaging.Kafka;
using BuildingBlocks.Messaging.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.Messaging.Tests;

public sealed class FakeProducer : IKafkaProducer
{
    public ConcurrentQueue<KafkaMessage> Sent { get; } = new();
    public Func<KafkaMessage, bool> Fails { get; set; } = _ => false;

    public Task ProduceAsync(KafkaMessage message, CancellationToken ct = default)
    {
        if (Fails(message)) throw new InvalidOperationException("broker says no");
        Sent.Enqueue(message);
        return Task.CompletedTask;
    }
}

public sealed class FakeOutboxStore(params OutboxRecord[] records) : IOutboxStore, IOutboxBatch
{
    public IReadOnlyList<OutboxRecord> Records => records;
    public List<Guid> Published { get; } = [];
    public List<OutboxFailure> Failures { get; } = [];
    public bool Busy { get; set; }

    public Task<IOutboxBatch?> LockBatchAsync(int batchSize, DateTime now, CancellationToken ct) =>
        Task.FromResult<IOutboxBatch?>(Busy ? null : this);

    public Task CompleteAsync(
        IReadOnlyCollection<Guid> published, DateTime processedAt, IReadOnlyCollection<OutboxFailure> failures, CancellationToken ct)
    {
        Published.AddRange(published);
        Failures.AddRange(failures);
        return Task.CompletedTask;
    }

    public Task<long> CountPendingAsync(CancellationToken ct) => Task.FromResult((long)(records.Length - Published.Count));
    public Task<int> DeleteProcessedAsync(DateTime processedBefore, int limit, CancellationToken ct) => Task.FromResult(0);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>In-memory inbox: remembers a pair only when the work succeeded, like a rolled-back transaction would.</summary>
public sealed class FakeInbox : IInboxStore
{
    private readonly HashSet<(Guid, string)> _seen = [];

    public async Task<bool> ExecuteOnceAsync(Guid messageId, string consumer, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        if (_seen.Contains((messageId, consumer))) return false;
        await work(ct);
        _seen.Add((messageId, consumer));
        return true;
    }
}

public sealed class Script
{
    public int Calls { get; set; }
    public Func<int, Exception?> Throw { get; set; } = _ => null;
}

public sealed class ScriptedHandler(Script script) : IEventHandler
{
    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct) =>
        script.Throw(++script.Calls) is { } ex ? Task.FromException(ex) : Task.CompletedTask;
}

public static class Make
{
    public static ServiceProvider Services(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddSingleton<MessagingMetrics>();
        configure(services);
        return services.BuildServiceProvider();
    }

    public static OutboxPublisher Publisher(ServiceProvider sp, IKafkaProducer producer, TimeProvider time) =>
        new(sp.GetRequiredService<IServiceScopeFactory>(), producer,
            Options.Create(new OutboxOptions { Source = "identity" }), time, sp.GetRequiredService<MessagingMetrics>(),
            NullLogger<OutboxPublisher>.Instance);

    public static OutboxRecord Row(string aggregate, int attempts = 0, string payload = """{"userId":"x"}""", string headers = "{}") =>
        new(Guid.NewGuid(), "User", aggregate, "identity.user-events", "identity.user-registered.v1", payload, headers,
            new DateTime(2026, 12, 2, 9, 30, 12, 123, DateTimeKind.Utc), attempts);

    public static EventEnvelope Envelope(string type = "test.thing-happened.v1") =>
        EventEnvelope.Parse(Encoding.UTF8.GetBytes(
            $$$"""{"id":"{{{Guid.NewGuid()}}}","type":"{{{type}}}","source":"test","occurredAt":"2026-12-02T09:30:12.123Z","data":{"n":1}}"""));
}
