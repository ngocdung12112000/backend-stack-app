using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.Messaging.Kafka;

public sealed record KafkaMessage(string Topic, string? Key, byte[]? Value, IReadOnlyDictionary<string, string> Headers);

public interface IKafkaProducer
{
    /// <summary>Completes only when the broker has acknowledged the message (delivery report). Throws otherwise.</summary>
    Task ProduceAsync(KafkaMessage message, CancellationToken ct = default);
}

/// <summary>
/// Idempotent producer (docs/04 section 3.1: acks=all, enable.idempotence=true, linger.ms=5, lz4). Created on first use, so a
/// missing or unreachable broker never affects start-up.
/// </summary>
public sealed class KafkaProducer(IOptions<KafkaOptions> options, TimeProvider time, ILogger<KafkaProducer> logger)
    : IKafkaProducer, IDisposable
{
    private readonly object _gate = new();
    private IProducer<string, byte[]>? _producer;
    private volatile bool _fatal;
    private long _lastErrorLogTicks;
    private bool _disposed;

    public static ProducerConfig BuildConfig(KafkaOptions o) => new()
    {
        BootstrapServers = o.BootstrapServers,
        ClientId = o.ClientId ?? Environment.MachineName,
        Acks = Acks.All,
        EnableIdempotence = true,
        LingerMs = 5,
        CompressionType = CompressionType.Lz4,
        MessageTimeoutMs = o.MessageTimeoutMs,
    };

    public async Task ProduceAsync(KafkaMessage message, CancellationToken ct = default)
    {
        var headers = new Headers();
        foreach (var (name, value) in message.Headers) headers.Add(name, Encoding.UTF8.GetBytes(value));

        // librdkafka accepts a null key or value; the annotations of Message<,> do not say so.
        var result = await Producer().ProduceAsync(
            message.Topic, new Message<string, byte[]> { Key = message.Key!, Value = message.Value!, Headers = headers }, ct);

        if (result.Status != PersistenceStatus.Persisted)
            throw new InvalidOperationException($"Kafka did not confirm the write to {message.Topic} (status {result.Status}).");
    }

    private IProducer<string, byte[]> Producer()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!options.Value.IsConfigured) throw new InvalidOperationException("Kafka:BootstrapServers is not configured.");

            if (_fatal && _producer is not null)
            {
                logger.LogWarning("Recreating the Kafka producer after a fatal error");
                _producer.Dispose();
                _producer = null;
                _fatal = false;
            }

            return _producer ??= new ProducerBuilder<string, byte[]>(BuildConfig(options.Value))
                .SetErrorHandler((_, e) => OnError(e))
                .SetLogHandler((_, m) => logger.LogDebug("librdkafka {Facility}: {Message}", m.Facility, m.Message))
                .Build();
        }
    }

    private void OnError(Error error)
    {
        if (error.IsFatal)
        {
            _fatal = true;
            logger.LogError("Fatal Kafka producer error {Code}: {Reason}", error.Code, error.Reason);
            return;
        }

        // A broker outage raises these continuously; one warning per 30 s is enough.
        var now = time.GetUtcNow().UtcTicks;
        var last = Interlocked.Read(ref _lastErrorLogTicks);
        if (now - last < TimeSpan.FromSeconds(30).Ticks || Interlocked.CompareExchange(ref _lastErrorLogTicks, now, last) != last) return;
        logger.LogWarning("Kafka producer error {Code}: {Reason}", error.Code, error.Reason);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_producer is null) return;
            _producer.Flush(TimeSpan.FromSeconds(3)); // anything not confirmed stays unprocessed in the outbox
            _producer.Dispose();
            _producer = null;
        }
    }
}
