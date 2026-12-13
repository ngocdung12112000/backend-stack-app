using System.Text;
using System.Text.Json;
using BuildingBlocks.Messaging.Kafka;
using BuildingBlocks.Messaging.Outbox;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace BuildingBlocks.Messaging.Tests;

public class EnvelopeAndOutboxTests
{
    [Fact]
    public void ToMessage_BuildsTheDocumentedEnvelope_KeyedByAggregateId()
    {
        var row = Make.Row("user-1", headers: """{"source":"identity","correlationId":"req-1","traceparent":"00-abc-def-01"}""");

        var message = OutboxPublisher.ToMessage(row, "fallback");

        message.Topic.Should().Be("identity.user-events");
        message.Key.Should().Be("user-1");
        using var json = JsonDocument.Parse(message.Value!);
        var root = json.RootElement;
        root.GetProperty("id").GetGuid().Should().Be(row.Id);
        root.GetProperty("type").GetString().Should().Be("identity.user-registered.v1");
        root.GetProperty("source").GetString().Should().Be("identity");
        root.GetProperty("occurredAt").GetString().Should().Be("2026-12-02T09:30:12.123Z");
        root.GetProperty("correlationId").GetString().Should().Be("req-1");
        root.GetProperty("causationId").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("traceparent").GetString().Should().Be("00-abc-def-01");
        root.GetProperty("data").GetProperty("userId").GetString().Should().Be("x");
        message.Headers.Should().Contain(MessageHeaders.Id, row.Id.ToString())
            .And.Contain(MessageHeaders.CorrelationId, "req-1")
            .And.Contain(MessageHeaders.Traceparent, "00-abc-def-01")
            .And.NotContainKey(MessageHeaders.CausationId);

        EventEnvelope.Parse(message.Value).Id.Should().Be(row.Id);
    }

    [Fact]
    public void ToMessage_UsesTheServiceName_WhenTheRowHasNoSource() =>
        EventEnvelope.Parse(OutboxPublisher.ToMessage(Make.Row("a"), "identity").Value).Source.Should().Be("identity");

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"type":"t","source":"s","occurredAt":"2026-12-02T09:30:12Z","data":{}}""")]
    [InlineData("""{"id":"nope","type":"t","source":"s","occurredAt":"2026-12-02T09:30:12Z","data":{}}""")]
    [InlineData("""{"id":"0193f1c2-0000-7000-8000-000000000001","source":"s","occurredAt":"2026-12-02T09:30:12Z","data":{}}""")]
    [InlineData("""{"id":"0193f1c2-0000-7000-8000-000000000001","type":"t","source":"s","occurredAt":"yesterday","data":{}}""")]
    [InlineData("""{"id":"0193f1c2-0000-7000-8000-000000000001","type":"t","source":"s","occurredAt":"2026-12-02T09:30:12Z"}""")]
    public void Parse_RejectsInvalidEnvelopesAsPoison(string json)
    {
        var parse = () => EventEnvelope.Parse(Encoding.UTF8.GetBytes(json));

        parse.Should().Throw<PoisonMessageException>();
    }

    [Fact]
    public void DataAs_WithTheWrongShape_IsPoison()
    {
        var read = () => Make.Envelope().DataAs<WrongShape>();

        read.Should().Throw<PoisonMessageException>();
    }

    private sealed record WrongShape(Guid N);

    [Fact]
    public void ProducerConfig_FollowsDocs04()
    {
        var config = KafkaProducer.BuildConfig(new KafkaOptions { BootstrapServers = "kafka:9092" });

        config.Acks.Should().Be(Acks.All);
        config.EnableIdempotence.Should().BeTrue();
        config.LingerMs.Should().Be(5);
        config.CompressionType.Should().Be(CompressionType.Lz4);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(10_000, 30)]
    public void Backoff_DoublesUpToTheCap(int attempts, int seconds) =>
        new OutboxOptions().BackoffFor(attempts).Should().Be(TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task Publisher_StopsAFailedAggregate_ButPublishesTheOthers()
    {
        var rows = new[] { Make.Row("a", attempts: 2), Make.Row("b"), Make.Row("a"), Make.Row("b") };
        var store = new FakeOutboxStore(rows);
        var producer = new FakeProducer { Fails = m => m.Key == "a" };
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        await using var sp = Make.Services(s => s.AddSingleton<IOutboxStore>(store));

        var cycle = await Make.Publisher(sp, producer, time).PublishPendingAsync(default);

        cycle.Should().Be(new OutboxCycle(4, 2, 1));
        store.Published.Should().BeEquivalentTo([rows[1].Id, rows[3].Id]);
        producer.Sent.Select(m => m.Headers[MessageHeaders.Id]).Should().Equal(rows[1].Id.ToString(), rows[3].Id.ToString());
        var failure = store.Failures.Should().ContainSingle().Subject;
        failure.Id.Should().Be(rows[0].Id, "the later row of the same aggregate is not even tried");
        failure.Error.Should().Contain("broker says no");
        failure.NextAttemptAt.Should().Be(time.GetUtcNow().UtcDateTime.AddSeconds(4), "this was the third attempt");
    }

    [Fact]
    public async Task Publisher_CountsARowWithUnreadablePayloadAsFailed()
    {
        var store = new FakeOutboxStore(Make.Row("a", payload: "{broken"));
        await using var sp = Make.Services(s => s.AddSingleton<IOutboxStore>(store));

        var cycle = await Make.Publisher(sp, new FakeProducer(), TimeProvider.System).PublishPendingAsync(default);

        cycle.Failed.Should().Be(1);
        store.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Publisher_DoesNothing_WhileAnotherRelayHoldsTheLock()
    {
        var store = new FakeOutboxStore(Make.Row("a")) { Busy = true };
        var producer = new FakeProducer();
        await using var sp = Make.Services(s => s.AddSingleton<IOutboxStore>(store));

        (await Make.Publisher(sp, producer, TimeProvider.System).PublishPendingAsync(default)).Should().Be(OutboxCycle.Empty);

        producer.Sent.Should().BeEmpty();
    }
}
