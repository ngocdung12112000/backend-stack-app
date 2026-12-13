using System.Diagnostics;
using System.Text.Json;
using BuildingBlocks.Messaging.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static BuildingBlocks.Messaging.IntegrationTests.MessagingFixture;

namespace BuildingBlocks.Messaging.IntegrationTests;

[Collection(MessagingCollection.Name)]
public sealed class OutboxRelayTests(MessagingFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static string NewTopic() => "test.outbox-" + Guid.NewGuid().ToString("N");

    private static int Seq(Received message) => JsonDocument.Parse(message.Value).RootElement.GetProperty("data").GetProperty("seq").GetInt32();

    private async Task<bool> AllProcessed() => (await fixture.OutboxAsync()).All(r => r.ProcessedAt is not null);

    private static async Task RunAsync(IHost host, Func<Task> test)
    {
        using (host)
        {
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
    }

    [Fact]
    public async Task Outbox_PublishesTheEnvelopeKeyedByAggregateId_AndSetsProcessedAt()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateTopicAsync(topic);
        var id = await fixture.AddOutboxRowAsync("thing-1", topic, sequence: 7);

        await RunAsync(fixture.BuildRelayHost(), async () =>
        {
            var message = (await fixture.Kafka.ReadAsync(topic, m => m.Count >= 1)).Should().ContainSingle().Subject;
            message.Key.Should().Be("thing-1");
            message.Headers.Should().Contain(MessageHeaders.Id, id.ToString()).And.Contain(MessageHeaders.Type, "test.thing-happened.v1");
            var envelope = EventEnvelope.Parse(System.Text.Encoding.UTF8.GetBytes(message.Value));
            envelope.Id.Should().Be(id);
            envelope.Source.Should().Be("test");
            Seq(message).Should().Be(7);

            await Eventually(AllProcessed, "the row is marked processed");
            var row = (await fixture.OutboxAsync()).Single();
            row.Attempts.Should().Be(0);
            row.LastError.Should().BeNull();
        });
    }

    [Fact]
    public async Task Outbox_KeepsTheOrderOfEveryAggregate_AcrossBatches()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateTopicAsync(topic);
        var start = DateTime.UtcNow.AddMinutes(-1);
        for (var i = 0; i < 250; i++) await fixture.AddOutboxRowAsync($"thing-{i % 5}", topic, i, start.AddMilliseconds(i));

        await RunAsync(fixture.BuildRelayHost(), async () =>
        {
            var messages = await fixture.Kafka.ReadAsync(topic, m => m.Count >= 250);

            messages.Should().HaveCount(250);
            foreach (var aggregate in messages.GroupBy(m => m.Key))
                aggregate.Select(Seq).Should().BeInAscendingOrder().And.HaveCount(50);
        });
    }

    [Fact]
    public async Task Outbox_TwoRelaysOnOneDatabase_PublishEveryRowExactlyOnce_InOrder()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateTopicAsync(topic);
        var start = DateTime.UtcNow.AddMinutes(-1);
        for (var i = 0; i < 500; i++) await fixture.AddOutboxRowAsync($"thing-{i % 7}", topic, i, start.AddMilliseconds(i));

        using var first = fixture.BuildRelayHost();
        using var second = fixture.BuildRelayHost();
        await Task.WhenAll(first.StartAsync(), second.StartAsync());
        await Eventually(AllProcessed, "every row is processed", 60);
        // Read a little longer than needed so that a duplicate would show up.
        var messages = await fixture.Kafka.ReadAsync(topic, m => m.Count > 500, TimeSpan.FromSeconds(8));
        await Task.WhenAll(first.StopAsync(), second.StopAsync());

        messages.Should().HaveCount(500);
        messages.Select(m => m.Headers[MessageHeaders.Id]).Should().OnlyHaveUniqueItems();
        foreach (var aggregate in messages.GroupBy(m => m.Key)) aggregate.Select(Seq).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task Outbox_ASecondRelayStandsDown_WhileTheFirstHoldsABatch()
    {
        await fixture.AddOutboxRowAsync("thing-1", "unused");
        await fixture.AddOutboxRowAsync("thing-2", "unused");
        using var host = fixture.BuildRelayHost(); // not started: the stores are driven by hand
        await using var scopeA = host.Services.CreateAsyncScope();
        await using var scopeB = host.Services.CreateAsyncScope();
        var a = scopeA.ServiceProvider.GetRequiredService<IOutboxStore>();
        var b = scopeB.ServiceProvider.GetRequiredService<IOutboxStore>();

        await using (var batch = await a.LockBatchAsync(1, DateTime.UtcNow, default))
        {
            batch!.Records.Should().ContainSingle();
            (await b.LockBatchAsync(10, DateTime.UtcNow, default)).Should().BeNull();

            // Request threads keep inserting while a batch is held (READ COMMITTED: no gap locks).
            var watch = Stopwatch.StartNew();
            await fixture.AddOutboxRowAsync("thing-3", "unused");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        } // disposed without completing: nothing changes

        await using var next = await b.LockBatchAsync(10, DateTime.UtcNow, default);
        next!.Records.Should().HaveCount(3);
    }

    [Fact]
    public async Task Outbox_AFailingRow_HoldsBackItsOwnAggregateOnly()
    {
        var good = NewTopic();
        var missing = NewTopic(); // not created yet, and the broker does not auto-create
        await fixture.Kafka.CreateTopicAsync(good, 1);
        var start = DateTime.UtcNow.AddMinutes(-1);
        var blocked = await fixture.AddOutboxRowAsync("a", missing, 1, start);
        await fixture.AddOutboxRowAsync("a", good, 2, start.AddMilliseconds(1));
        await fixture.AddOutboxRowAsync("b", good, 3, start.AddMilliseconds(2));

        await RunAsync(fixture.BuildRelayHost(), async () =>
        {
            await Eventually(async () => (await fixture.OutboxAsync()).Single(r => r.Id == blocked).Attempts >= 2, "the row failed twice");
            await fixture.AddOutboxRowAsync("c", good, 4);
            await Eventually(async () => (await fixture.OutboxAsync()).Count(r => r.ProcessedAt is not null) == 2, "b and c are published");

            var rows = await fixture.OutboxAsync();
            rows.Where(r => r.AggregateId == "a").Should().OnlyContain(r => r.ProcessedAt == null);
            rows.Single(r => r.Id == blocked).LastError.Should().NotBeNullOrEmpty();
            rows.Where(r => r.AggregateId == "a" && r.Id != blocked).Single().Attempts.Should().Be(0, "it must wait for the first one");

            await fixture.Kafka.CreateTopicAsync(missing, 1);
            await Eventually(AllProcessed, "the blocked aggregate is published", 60);
            var onGood = await fixture.Kafka.ReadAsync(good, m => m.Count >= 3);
            onGood.Select(Seq).Should().Equal(3, 4, 2);
        });
    }

    [Fact]
    public async Task Outbox_BrokerDown_KeepsRows_AndDeliversThemInOrderAfterRecovery()
    {
        var topic = NewTopic();
        await fixture.Kafka.CreateTopicAsync(topic, 1);

        await RunAsync(fixture.BuildRelayHost(), async () =>
        {
            await fixture.AddOutboxRowAsync("a", topic, 0);
            await Eventually(AllProcessed, "the first row is published");

            await fixture.Kafka.StopAsync();
            try
            {
                var first = await fixture.AddOutboxRowAsync("a", topic, 1);
                await fixture.AddOutboxRowAsync("a", topic, 2);
                await Eventually(async () => (await fixture.OutboxAsync()).Single(r => r.Id == first).Attempts >= 1, "a failure is recorded");

                var watch = Stopwatch.StartNew();
                await fixture.AddOutboxRowAsync("a", topic, 3);
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "writing requests must not wait for the broker");
                (await fixture.OutboxAsync()).Count(r => r.ProcessedAt is null).Should().Be(3);
            }
            finally
            {
                await fixture.Kafka.StartAsync();
            }

            await Eventually(AllProcessed, "everything is published after recovery", 60);
            var messages = await fixture.Kafka.ReadAsync(topic, m => m.Count >= 4);
            // At-least-once: a duplicate would be legal here, a gap or a reordering would not.
            messages.Select(Seq).Distinct().Should().Equal(0, 1, 2, 3);
        });
    }

    [Fact]
    public async Task Outbox_WithoutKafkaConfigured_TheHostRuns_AndRowsAccumulate()
    {
        await fixture.AddOutboxRowAsync("a", "unused");

        await RunAsync(fixture.BuildHost((s, c) => s.AddMySqlOutboxRelay<TestDb>(c, "test"), bootstrapServers: ""), async () =>
        {
            await Task.Delay(1000);

            var row = (await fixture.OutboxAsync()).Single();
            row.ProcessedAt.Should().BeNull();
            row.Attempts.Should().Be(0);
        });
    }

    [Fact]
    public async Task Outbox_Cleanup_DeletesOnlyRowsProcessedMoreThanSevenDaysAgo()
    {
        var now = DateTime.UtcNow;
        for (var i = 0; i < 1003; i++) // more than one delete chunk
            await fixture.AddOutboxRowAsync("old", "unused", occurredAt: now.AddDays(-9), processedAt: now.AddDays(-8));
        var recent = await fixture.AddOutboxRowAsync("recent", "unused", occurredAt: now.AddDays(-9), processedAt: now.AddDays(-6));
        var pending = await fixture.AddOutboxRowAsync("pending", "unused", occurredAt: now.AddDays(-30));
        using var host = fixture.BuildHost((s, c) => s.AddMySqlOutboxRelay<TestDb>(c, "test"), bootstrapServers: "");
        var maintenance = host.Services.GetServices<IHostedService>().OfType<OutboxMaintenance>().Single();

        (await maintenance.CleanupAsync(default)).Should().Be(1003);

        (await fixture.OutboxAsync()).Select(r => r.Id).Should().BeEquivalentTo([recent, pending]);
        (await maintenance.RefreshPendingAsync(default)).Should().Be(1);
    }
}
