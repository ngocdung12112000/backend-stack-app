using System.Net;
using System.Text.Json;
using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.IntegrationTests;
using Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Identity.IntegrationTests;

/// <summary>The outbox relay wired into identity: real schema and migrations, real Kafka.</summary>
[Collection(IdentityCollection.Name)]
public sealed class OutboxRelayTests(IdentityFactory factory)
{
    private const string Topic = "identity.user-events";

    private WebApplicationFactory<Program> WithKafka(string bootstrapServers) => factory.WithWebHostBuilder(b =>
    {
        b.UseSetting("Kafka:BootstrapServers", bootstrapServers);
        b.UseSetting("Kafka:MessageTimeoutMs", "2000");
        b.UseSetting("Outbox:PendingCountIntervalMs", "200");
    });

    private static async Task<(Guid UserId, string Email)> Register(HttpClient client)
    {
        var email = IdentityClient.NewEmail();
        var response = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            client, "/api/v1/auth/register", new { email, password = IdentityClient.Password, fullName = "Relay Test" });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (body.GetProperty("userId").GetGuid(), email);
    }

    private static async Task<OutboxMessage> WaitForRow(IServiceProvider services, Guid userId, Func<OutboxMessage, bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            using var scope = services.CreateScope();
            var row = await scope.ServiceProvider.GetRequiredService<IdentityDb>().Outbox.AsNoTracking()
                .SingleAsync(m => m.AggregateId == userId.ToString() && m.EventType == "identity.user-registered.v1");
            if (until(row)) return row;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Outbox row stayed at attempts={row.Attempts}: {row.LastError}");
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task F01_Outbox_UserRegistered_IsRelayedToKafkaKeyedByUserId_AndMetricsAreExposed()
    {
        await using var kafka = new KafkaTestBroker();
        await kafka.StartAsync();
        await kafka.CreateEventTopicAsync(Topic);
        await using var app = WithKafka(kafka.BootstrapServers);
        using var client = app.CreateClient();

        var (userId, email) = await Register(client);

        var row = await WaitForRow(app.Services, userId, r => r.ProcessedAt is not null);
        var messages = await kafka.ReadAsync(Topic, m => m.Any(x => x.Key == userId.ToString()));
        var message = messages.Should().ContainSingle(m => m.Key == userId.ToString()).Subject;
        message.Headers[MessageHeaders.Id].Should().Be(row.Id.ToString());
        var envelope = JsonDocument.Parse(message.Value).RootElement;
        envelope.GetProperty("id").GetGuid().Should().Be(row.Id);
        envelope.GetProperty("type").GetString().Should().Be("identity.user-registered.v1");
        envelope.GetProperty("source").GetString().Should().Be("identity");
        envelope.GetProperty("data").GetProperty("userId").GetGuid().Should().Be(userId);
        envelope.GetProperty("data").GetProperty("email").GetString().Should().Be(email);

        await Task.Delay(1000); // pending gauge refresh and the exporter's scrape cache
        var metrics = await client.GetStringAsync("/metrics");
        metrics.Should().Contain("# TYPE outbox_pending_messages gauge")
            .And.Contain("# TYPE outbox_publish_duration_seconds histogram")
            .And.Contain("outbox_publish_duration_seconds_bucket")
            .And.Contain("# TYPE outbox_publish_failures_total counter")
            .And.NotContain("outbox_publish_failures_total_total")
            .And.NotContain("seconds_seconds")
            .And.NotContain(userId.ToString());
    }

    [Fact]
    public async Task F01_Outbox_KafkaUnreachable_RegistrationAndReadinessStillWork_AndTheEventWaits()
    {
        await using var app = WithKafka("127.0.0.1:1");
        using var client = app.CreateClient();

        var (userId, _) = await Register(client);

        var row = await WaitForRow(app.Services, userId, r => r.Attempts >= 1);
        row.ProcessedAt.Should().BeNull();
        row.LastError.Should().NotBeNullOrEmpty();
        row.NextAttemptAt.Should().NotBeNull();
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Register(client)).UserId.Should().NotBe(userId);
    }

    [Fact]
    public async Task F01_Outbox_KafkaNotConfigured_RegistrationAndReadinessStillWork()
    {
        await using var app = WithKafka(string.Empty);
        using var client = app.CreateClient();

        var (userId, _) = await Register(client);

        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await WaitForRow(app.Services, userId, _ => true)).Attempts.Should().Be(0);
    }
}
