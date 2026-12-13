using System.Collections.Concurrent;
using BuildingBlocks.Messaging.Consumers;
using Microsoft.Extensions.Hosting;
using static BuildingBlocks.Messaging.IntegrationTests.MessagingFixture;

namespace BuildingBlocks.Messaging.IntegrationTests;

public sealed class Behaviour
{
    /// <summary>Gets the message and the 1-based call number for it; returns the exception to throw, or null.</summary>
    public Func<Guid, int, Exception?> Throw { get; set; } = (_, _) => null;

    public ConcurrentDictionary<Guid, int> Calls { get; } = new();
}

/// <summary>Writes the side effect first and fails afterwards, so a rollback is observable.</summary>
public sealed class RecordingHandler(TestDb db, Behaviour behaviour) : IEventHandler
{
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        db.Effects.Add(new Effect { MessageId = envelope.Id });
        await db.SaveChangesAsync(ct);
        var call = behaviour.Calls.AddOrUpdate(envelope.Id, 1, (_, n) => n + 1);
        if (behaviour.Throw(envelope.Id, call) is { } ex) throw ex;
    }
}

[Collection(MessagingCollection.Name)]
public sealed class ConsumerTests(MessagingFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static string NewTopic() => "test.consumer-" + Guid.NewGuid().ToString("N");

    private static string Envelope(Guid id) =>
        $$$"""{"id":"{{{id}}}","type":"test.thing-happened.v1","source":"test","occurredAt":"2026-12-02T09:30:12.123Z","data":{}}""";

    private Task<int> Effects(Guid id) => fixture.ScalarAsync($"SELECT COUNT(*) AS Value FROM effects WHERE message_id = '{id}'");

    private async Task RunAsync(string topic, Behaviour behaviour, TimeSpan retryDelay, Func<Task> test)
    {
        using IHost host = fixture.BuildConsumerHost<RecordingHandler>("tester-" + Guid.NewGuid().ToString("N"), topic, behaviour, retryDelay);
        await host.StartAsync();
        try
        {
            await test();
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Consumer_TheSameMessageDeliveredTwice_HasOneSideEffect()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateEventTopicAsync(topic, 1);
        var id = Guid.NewGuid();
        var marker = Guid.NewGuid();
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(id));
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(id));
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(marker)); // same partition: handled after both copies
        var behaviour = new Behaviour();

        await RunAsync(topic, behaviour, TimeSpan.FromSeconds(1), async () =>
        {
            await Eventually(async () => await Effects(marker) == 1, "the marker is handled");

            (await Effects(id)).Should().Be(1);
            behaviour.Calls[id].Should().Be(1);
            (await fixture.ScalarAsync($"SELECT COUNT(*) AS Value FROM inbox_messages WHERE message_id = '{id}'")).Should().Be(1);
        });
    }

    [Fact]
    public async Task Consumer_OffsetsAreCommitted_SoARestartDoesNotReprocess()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateEventTopicAsync(topic, 1);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var behaviour = new Behaviour();
        var name = "tester-" + Guid.NewGuid().ToString("N");
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(first)); // published before the group exists: earliest

        using (var host = fixture.BuildConsumerHost<RecordingHandler>(name, topic, behaviour, TimeSpan.FromSeconds(1)))
        {
            await host.StartAsync();
            await Eventually(async () => await Effects(first) == 1, "the first message is handled");
            await host.StopAsync();
        }

        // Without a committed offset the first message would come back; an empty inbox would then let it run again.
        await fixture.ResetAsync();
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(second));
        using var restarted = fixture.BuildConsumerHost<RecordingHandler>(name, topic, behaviour, TimeSpan.FromSeconds(1));
        await restarted.StartAsync();
        await Eventually(async () => await Effects(second) == 1, "the second message is handled", 60);
        await restarted.StopAsync();

        behaviour.Calls[first].Should().Be(1);
    }

    [Fact]
    public async Task Consumer_TransientFailure_MovesToTheRetryTopic_WithoutBlockingOthers_AndSucceedsAfterTheDelay()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateEventTopicAsync(topic, 1);
        var flaky = Guid.NewGuid();
        var healthy = Guid.NewGuid();
        // Fails the first delivery and its three in-process retries; every failed attempt must roll back.
        var behaviour = new Behaviour { Throw = (id, call) => id == flaky && call <= 4 ? new TimeoutException("db timeout") : null };
        var delay = TimeSpan.FromSeconds(8);
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(flaky));

        await RunAsync(topic, behaviour, delay, async () =>
        {
            var parked = (await fixture.Kafka.ReadAsync(topic + ".retry.1m", m => m.Count >= 1)).Should().ContainSingle().Subject;
            parked.Key.Should().Be("k");
            parked.Headers.Should().Contain(MessageHeaders.RetryRound, "1").And.Contain(MessageHeaders.OriginalTopic, topic);

            await fixture.Kafka.PublishAsync(topic, "k", Envelope(healthy));
            await Eventually(async () => await Effects(healthy) == 1, "a later message is handled", 6);
            (await Effects(flaky)).Should().Be(0, "its retry is not due yet and the failed attempts were rolled back");

            await Eventually(async () => await Effects(flaky) == 1, "the retry succeeds");
            (DateTime.UtcNow - parked.At).Should().BeGreaterThanOrEqualTo(delay - TimeSpan.FromSeconds(1));
            behaviour.Calls[flaky].Should().Be(5);
        });
    }

    [Fact]
    public async Task Consumer_AFailureThatNeverHeals_EndsInTheDeadLetterTopic()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateEventTopicAsync(topic, 1);
        var id = Guid.NewGuid();
        var behaviour = new Behaviour { Throw = (_, _) => new TimeoutException("still down") };
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(id));

        await RunAsync(topic, behaviour, TimeSpan.FromSeconds(1), async () =>
        {
            var dead = (await fixture.Kafka.ReadAsync(topic + ".dlq", m => m.Count >= 1, TimeSpan.FromSeconds(60)))
                .Should().ContainSingle().Subject;

            dead.Key.Should().Be("k");
            dead.Value.Should().Be(Envelope(id));
            dead.Headers.Should().Contain(MessageHeaders.ErrorKind, "transient-exhausted")
                .And.Contain(MessageHeaders.ErrorType, nameof(TimeoutException))
                .And.Contain(MessageHeaders.OriginalTopic, topic);
            behaviour.Calls[id].Should().Be(8, "four attempts from the topic and four from the retry topic");
            (await Effects(id)).Should().Be(0);
        });
    }

    [Fact]
    public async Task Consumer_PoisonMessages_GoStraightToTheDeadLetterTopic_AndTheRestContinues()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateEventTopicAsync(topic, 1);
        var invalid = Guid.NewGuid();
        var healthy = Guid.NewGuid();
        var behaviour = new Behaviour { Throw = (id, _) => id == invalid ? new PoisonMessageException("bad quantity") : null };
        await fixture.Kafka.PublishAsync(topic, "k", "this is not json");
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(invalid));
        await fixture.Kafka.PublishAsync(topic, "k", Envelope(healthy));

        await RunAsync(topic, behaviour, TimeSpan.FromSeconds(1), async () =>
        {
            await Eventually(async () => await Effects(healthy) == 1, "the healthy message is handled");
            var dead = await fixture.Kafka.ReadAsync(topic + ".dlq", m => m.Count >= 2);

            dead.Select(m => m.Value).Should().Equal("this is not json", Envelope(invalid));
            dead.Should().OnlyContain(m => m.Headers[MessageHeaders.ErrorKind] == "poison");
            behaviour.Calls[invalid].Should().Be(1, "validation errors are not retried");
            (await Effects(invalid)).Should().Be(0);
        });
    }
}
