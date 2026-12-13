namespace BuildingBlocks.Messaging.Kafka;

public sealed class KafkaOptions
{
    public const string Section = "Kafka";

    /// <summary>Empty means Kafka is not configured: nothing is published or consumed, outbox rows accumulate.</summary>
    public string? BootstrapServers { get; set; }

    /// <summary>Client id shown in broker logs and Kafka UI. Defaults to the machine name.</summary>
    public string? ClientId { get; set; }

    /// <summary>How long the producer keeps trying one message before reporting failure.</summary>
    public int MessageTimeoutMs { get; set; } = 10_000;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BootstrapServers);
}
