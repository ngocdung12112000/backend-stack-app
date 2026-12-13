using BuildingBlocks.Messaging.Consumers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Testcontainers.MySql;

namespace BuildingBlocks.Messaging.IntegrationTests;

public sealed class Effect
{
    public long Id { get; set; }
    public Guid MessageId { get; set; }
}

/// <summary>Stands in for a service DbContext: one side-effect table next to the outbox and inbox tables.</summary>
public sealed class TestDb(DbContextOptions<TestDb> options) : DbContext(options)
{
    public DbSet<Effect> Effects => Set<Effect>();

    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Effect>(e =>
    {
        e.ToTable("effects");
        e.Property(x => x.Id).HasColumnName("id");
        e.Property(x => x.MessageId).HasColumnName("message_id");
    });
}

public sealed record OutboxRow(Guid Id, string AggregateId, DateTime? ProcessedAt, int Attempts, string? LastError);

public sealed class MessagingFixture : IAsyncLifetime
{
    private readonly MySqlContainer _mysql = new MySqlBuilder().WithImage("mysql:8.4").WithDatabase("test")
        .WithUsername("test").WithPassword("test").Build();

    public KafkaTestBroker Kafka { get; } = new();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_mysql.StartAsync(), Kafka.StartAsync());
        await using var db = NewDb();
        // Same columns and indexes as identity.outbox_messages / inbox_messages.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE outbox_messages (
              id char(36) CHARACTER SET ascii NOT NULL PRIMARY KEY, aggregate_type varchar(100) NOT NULL,
              aggregate_id varchar(64) NOT NULL, topic varchar(150) NOT NULL, event_type varchar(150) NOT NULL,
              payload json NOT NULL, headers json NOT NULL, occurred_at datetime(6) NOT NULL, processed_at datetime(6) NULL,
              attempts int NOT NULL, last_error text NULL, next_attempt_at datetime(6) NULL,
              INDEX ix_occurred (processed_at, occurred_at), INDEX ix_next (processed_at, next_attempt_at));
            CREATE TABLE inbox_messages (
              message_id char(36) CHARACTER SET ascii NOT NULL, consumer varchar(100) NOT NULL, processed_at datetime(6) NOT NULL,
              PRIMARY KEY (message_id, consumer));
            CREATE TABLE effects (id bigint NOT NULL AUTO_INCREMENT PRIMARY KEY, message_id char(36) CHARACTER SET ascii NOT NULL);
            """);
    }

    public async Task DisposeAsync()
    {
        await Kafka.DisposeAsync();
        await _mysql.DisposeAsync();
    }

    public TestDb NewDb() => new(new DbContextOptionsBuilder<TestDb>()
        .UseMySql(_mysql.GetConnectionString(), new MySqlServerVersion(new Version(8, 4, 0))).Options);

    public async Task ResetAsync()
    {
        await using var db = NewDb();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM outbox_messages; DELETE FROM inbox_messages; DELETE FROM effects;");
    }

    /// <summary>A host like a service's: its own DI container, DbContext and whatever messaging the test registers.</summary>
    public IHost BuildHost(Action<IServiceCollection, IConfiguration> configure, string? bootstrapServers = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = bootstrapServers ?? Kafka.BootstrapServers,
            ["Kafka:MessageTimeoutMs"] = "3000",
            ["Outbox:PollIntervalMs"] = "100",
            ["Outbox:InitialBackoffMs"] = "300",
            ["Outbox:MaxBackoffMs"] = "1000",
            ["Outbox:PendingCountIntervalMs"] = "200",
        });
        builder.Services.AddDbContext<TestDb>(o =>
            o.UseMySql(_mysql.GetConnectionString(), new MySqlServerVersion(new Version(8, 4, 0))));
        configure(builder.Services, builder.Configuration);
        return builder.Build();
    }

    public IHost BuildRelayHost() => BuildHost((s, c) => s.AddMySqlOutboxRelay<TestDb>(c, "test"));

    public IHost BuildConsumerHost<THandler>(string name, string topic, Behaviour behaviour, TimeSpan retryDelay)
        where THandler : class, IEventHandler => BuildHost((s, c) =>
    {
        s.AddSingleton(behaviour);
        s.AddMySqlInbox<TestDb>();
        s.AddKafkaConsumer(c, name, k =>
        {
            k.Subscribe(topic).Handle<THandler>("test.thing-happened.v1");
            k.Options.RetryTopicDelay = retryDelay;
        });
    });

    public async Task<Guid> AddOutboxRowAsync(
        string aggregateId, string topic, int sequence = 0, DateTime? occurredAt = null, DateTime? processedAt = null)
    {
        var id = Guid.NewGuid();
        var payload = $$"""{"seq":{{sequence}}}""";
        await using var db = NewDb();
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO outbox_messages (id, aggregate_type, aggregate_id, topic, event_type, payload, headers, occurred_at, processed_at, attempts) " +
            "VALUES ({0}, 'Thing', {1}, {2}, 'test.thing-happened.v1', {3}, {4}, {5}, {6}, 0)",
            id, aggregateId, topic, payload, "{}", occurredAt ?? DateTime.UtcNow, processedAt!);
        return id;
    }

    public async Task<List<OutboxRow>> OutboxAsync()
    {
        await using var db = NewDb();
        return await db.Database.SqlQueryRaw<OutboxRow>(
            "SELECT id AS Id, aggregate_id AS AggregateId, processed_at AS ProcessedAt, attempts AS Attempts, last_error AS LastError " +
            "FROM outbox_messages ORDER BY occurred_at").ToListAsync();
    }

    public async Task<int> ScalarAsync(string sql)
    {
        await using var db = NewDb();
        return (await db.Database.SqlQueryRaw<int>(sql).ToListAsync()).Single();
    }

    public static async Task Eventually(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(100);
        }
    }
}

[CollectionDefinition(Name)]
public sealed class MessagingCollection : ICollectionFixture<MessagingFixture>
{
    public const string Name = "messaging";
}
