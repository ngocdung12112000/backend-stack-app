using BuildingBlocks.Messaging.Mongo;
using BuildingBlocks.Messaging.Outbox;
using MongoDB.Bson;
using MongoDB.Driver;
using Testcontainers.MongoDb;

namespace BuildingBlocks.Messaging.IntegrationTests;

public sealed class MongoOutboxFixture : IAsyncLifetime
{
    private readonly MongoDbContainer _mongo = new MongoDbBuilder().WithImage("mongo:7").WithReplicaSet().Build();

    public IMongoClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _mongo.StartAsync();
        Client = new MongoClient(_mongo.GetConnectionString());
    }

    public Task DisposeAsync() => _mongo.DisposeAsync().AsTask();
}

public sealed class MongoOutboxStoreTests(MongoOutboxFixture fixture) : IClassFixture<MongoOutboxFixture>
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();

    private IMongoDatabase Database() => fixture.Client.GetDatabase($"outbox_{Guid.NewGuid():N}");

    private static NewOutboxMessage Message(string aggregateId, string eventType) =>
        new("product", aggregateId, "catalog.product-events", eventType, """{"productId":"x"}""");

    private async Task AddAsync(IMongoDatabase db, params NewOutboxMessage[] messages)
    {
        using var session = await fixture.Client.StartSessionAsync();
        await new MongoOutbox(db, _clock).AddAsync(session, messages, CancellationToken.None);
    }

    private DateTime Now => _clock.Now.UtcDateTime;

    [Fact]
    public async Task Batch_KeepsWriteOrder_WhenRowsShareAnInstant()
    {
        var db = Database();
        await AddAsync(db, Message("p1", "first"), Message("p1", "second"), Message("p1", "third"));

        await using var batch = await new MongoOutboxStore(db, _clock).LockBatchAsync(10, Now, CancellationToken.None);

        batch!.Records.Select(r => r.EventType).Should().Equal("first", "second", "third");
        batch.Records[0].Should().Match<OutboxRecord>(r => r.AggregateType == "product" && r.AggregateId == "p1"
            && r.Topic == "catalog.product-events" && r.Payload == """{"productId":"x"}""" && r.Attempts == 0 && r.OccurredAt == Now);
    }

    [Fact]
    public async Task Batch_SkipsAggregate_WaitingForRetry()
    {
        var db = Database();
        var store = new MongoOutboxStore(db, _clock);
        await AddAsync(db, Message("p1", "first"), Message("p1", "second"), Message("p2", "other"));
        await using (var batch = await store.LockBatchAsync(10, Now, CancellationToken.None))
        {
            var failed = batch!.Records[0];
            await batch.CompleteAsync([], Now, [new OutboxFailure(failed.Id, "broker down", Now.AddMinutes(1))], CancellationToken.None);
        }

        await using (var waiting = await store.LockBatchAsync(10, Now, CancellationToken.None))
            waiting!.Records.Select(r => r.EventType).Should().Equal("other");

        await using var due = await store.LockBatchAsync(10, Now.AddMinutes(2), CancellationToken.None);
        due!.Records.Select(r => r.EventType).Should().Equal("first", "second", "other");
        due.Records[0].Attempts.Should().Be(1);
    }

    [Fact]
    public async Task Complete_MarksPublishedRows_SoTheyDoNotReturn()
    {
        var db = Database();
        var store = new MongoOutboxStore(db, _clock);
        await AddAsync(db, Message("p1", "first"), Message("p1", "second"));
        await using (var batch = await store.LockBatchAsync(10, Now, CancellationToken.None))
            await batch!.CompleteAsync([batch.Records[0].Id], Now, [], CancellationToken.None);

        (await store.CountPendingAsync(CancellationToken.None)).Should().Be(1);
        await using var next = await store.LockBatchAsync(10, Now, CancellationToken.None);
        next!.Records.Select(r => r.EventType).Should().Equal("second");
    }

    [Fact]
    public async Task SecondStore_GetsNull_WhileFirstHoldsBatch()
    {
        var db = Database();
        await AddAsync(db, Message("p1", "first"));
        var first = await new MongoOutboxStore(db, _clock).LockBatchAsync(10, Now, CancellationToken.None);

        (await new MongoOutboxStore(db, _clock).LockBatchAsync(10, Now, CancellationToken.None)).Should().BeNull();

        await first!.DisposeAsync();
        await using var after = await new MongoOutboxStore(db, _clock).LockBatchAsync(10, Now, CancellationToken.None);
        after!.Records.Should().HaveCount(1);
    }

    [Fact]
    public async Task ExpiredLease_IsTakenOver()
    {
        var db = Database();
        await AddAsync(db, Message("p1", "first"));
        await using var dead = await new MongoOutboxStore(db, _clock).LockBatchAsync(10, Now, CancellationToken.None);

        _clock.Now = _clock.Now.AddSeconds(61);

        await using var batch = await new MongoOutboxStore(db, _clock).LockBatchAsync(10, Now, CancellationToken.None);
        batch!.Records.Should().HaveCount(1);
    }

    [Fact]
    public async Task Lease_IsRenewed_WhileBatchIsHeld()
    {
        var db = Database();
        await AddAsync(db, Message("p1", "first"));
        var lease = TimeSpan.FromSeconds(1.5);
        await using var held = await new MongoOutboxStore(db, TimeProvider.System, lease)
            .LockBatchAsync(10, DateTime.UtcNow, CancellationToken.None);

        await Task.Delay(TimeSpan.FromSeconds(3));

        (await new MongoOutboxStore(db, TimeProvider.System, lease).LockBatchAsync(10, DateTime.UtcNow, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task AbortedTransaction_LeavesNoRow()
    {
        var db = Database();
        var outbox = new MongoOutbox(db, _clock);
        await outbox.EnsureIndexesAsync(CancellationToken.None);
        using (var session = await fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            await outbox.AddAsync(session, [Message("p1", "first")], CancellationToken.None);
            await session.AbortTransactionAsync();
        }

        (await new MongoOutboxStore(db, _clock).CountPendingAsync(CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task DeleteProcessed_RespectsLimit()
    {
        var db = Database();
        var store = new MongoOutboxStore(db, _clock);
        await AddAsync(db, Message("p1", "a"), Message("p1", "b"), Message("p1", "c"), Message("p1", "pending"));
        await using (var batch = await store.LockBatchAsync(10, Now, CancellationToken.None))
            await batch!.CompleteAsync(batch.Records.Take(3).Select(r => r.Id).ToArray(), Now, [], CancellationToken.None);

        (await store.DeleteProcessedAsync(Now.AddDays(1), 2, CancellationToken.None)).Should().Be(2);
        (await store.DeleteProcessedAsync(Now.AddDays(1), 2, CancellationToken.None)).Should().Be(1);
        (await db.GetCollection<BsonDocument>("outbox_messages").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
    }
}
