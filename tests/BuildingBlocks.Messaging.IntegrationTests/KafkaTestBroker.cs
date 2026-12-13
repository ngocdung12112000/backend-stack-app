using System.Net;
using System.Net.Sockets;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace BuildingBlocks.Messaging.IntegrationTests;

public sealed record Received(string Topic, string? Key, string Value, IReadOnlyDictionary<string, string> Headers, DateTime At);

/// <summary>
/// Single-node KRaft broker from the same image as stackshop-infra (apache/kafka). The host port is fixed for the lifetime of the
/// fixture, so the broker can be stopped and started again. Auto topic creation is off, as everywhere else.
/// Also linked into Identity.IntegrationTests.
/// </summary>
public sealed class KafkaTestBroker : IAsyncDisposable
{
    private readonly IContainer _container;

    public KafkaTestBroker()
    {
        var port = FreePort();
        BootstrapServers = $"127.0.0.1:{port}";
        _container = new ContainerBuilder()
            .WithImage("apache/kafka:3.8.1")
            .WithPortBinding(port, 9094)
            .WithEnvironment("KAFKA_NODE_ID", "1")
            .WithEnvironment("KAFKA_PROCESS_ROLES", "broker,controller")
            .WithEnvironment("KAFKA_CONTROLLER_QUORUM_VOTERS", "1@localhost:9093")
            .WithEnvironment("KAFKA_CONTROLLER_LISTENER_NAMES", "CONTROLLER")
            .WithEnvironment("KAFKA_LISTENERS", "INTERNAL://:9092,CONTROLLER://:9093,EXTERNAL://:9094")
            .WithEnvironment("KAFKA_ADVERTISED_LISTENERS", $"INTERNAL://localhost:9092,EXTERNAL://127.0.0.1:{port}")
            .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "INTERNAL:PLAINTEXT,CONTROLLER:PLAINTEXT,EXTERNAL:PLAINTEXT")
            .WithEnvironment("KAFKA_INTER_BROKER_LISTENER_NAME", "INTERNAL")
            .WithEnvironment("KAFKA_AUTO_CREATE_TOPICS_ENABLE", "false")
            .WithEnvironment("KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_MIN_ISR", "1")
            .WithEnvironment("KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS", "0")
            .WithEnvironment("KAFKA_HEAP_OPTS", "-Xms256m -Xmx512m")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Kafka Server started"))
            .Build();
    }

    public string BootstrapServers { get; }

    public async Task StartAsync()
    {
        await _container.StartAsync();
        await WaitUntilReadyAsync();
    }

    public Task StopAsync() => _container.StopAsync();

    public async Task CreateTopicAsync(string name, int partitions = 3)
    {
        using var admin = Admin();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = name, NumPartitions = partitions, ReplicationFactor = 1 }]);
    }

    /// <summary>The source topic with its retry and dead-letter topics, laid out like local/init/kafka/create-topics.sh.</summary>
    public async Task CreateEventTopicAsync(string name, int partitions = 3)
    {
        await CreateTopicAsync(name, partitions);
        await CreateTopicAsync(name + ".retry.1m", partitions);
        await CreateTopicAsync(name + ".dlq", 1);
    }

    /// <summary>Reads from the beginning until <paramref name="done"/> is satisfied (or the timeout passes).</summary>
    public Task<List<Received>> ReadAsync(string topic, Func<List<Received>, bool> done, TimeSpan? timeout = null) => Task.Run(() =>
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers,
            GroupId = "assert-" + Guid.NewGuid().ToString("N"),
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe(topic);
        var received = new List<Received>();
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!done(received) && DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(200)) is not { Message: { } m } result) continue;
            var headers = m.Headers.ToDictionary(h => h.Key, h => Encoding.UTF8.GetString(h.GetValueBytes()));
            received.Add(new Received(result.Topic, m.Key, m.Value, headers, m.Timestamp.UtcDateTime));
        }

        consumer.Close();
        return received;
    });

    public async Task PublishAsync(string topic, string key, string value)
    {
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build();
        await producer.ProduceAsync(topic, new Message<string, string> { Key = key, Value = value });
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();

    private async Task WaitUntilReadyAsync()
    {
        // After a restart the log line of the first start satisfies the wait strategy, so ask the broker itself.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var admin = Admin();
                await Task.Run(() => admin.GetMetadata(TimeSpan.FromSeconds(2)));
                return;
            }
            catch (KafkaException) when (attempt < 30)
            {
                await Task.Delay(500);
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
