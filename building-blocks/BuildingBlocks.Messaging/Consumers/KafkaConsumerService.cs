using System.Globalization;
using System.Text;
using BuildingBlocks.Messaging.Kafka;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.Messaging.Consumers;

/// <summary>
/// Runs one logical consumer as two Kafka consumers: the source topics (group = name) and their retry topics (group = name.retry).
/// Offsets are committed manually after handling. The retry consumer pauses a partition until its head message is due and keeps
/// polling, so the delay blocks neither the source topics nor group membership.
/// </summary>
public sealed class KafkaConsumerService(
    KafkaConsumerOptions options, MessageProcessor processor, IOptions<KafkaOptions> kafka, TimeProvider time, ILogger logger)
    : BackgroundService
{
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ErrorDelay = TimeSpan.FromSeconds(1);

    public static ConsumerConfig BuildConfig(KafkaOptions o, string groupId) => new()
    {
        BootstrapServers = o.BootstrapServers,
        ClientId = o.ClientId ?? Environment.MachineName,
        GroupId = groupId,
        EnableAutoCommit = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,
        AllowAutoCreateTopics = false,
    };

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!kafka.Value.IsConfigured)
        {
            logger.LogWarning("Kafka:BootstrapServers is not configured; consumer {Consumer} is off", options.Name);
            return Task.CompletedTask;
        }

        // Consume() blocks, so both loops run off the start-up path.
        var retryTopics = options.Topics.Select(KafkaConsumerOptions.RetryTopic).ToList();
        return Task.WhenAll(
            Task.Run(() => RunAsync(options.Name, options.Topics, stoppingToken), CancellationToken.None),
            Task.Run(() => RunAsync(options.RetryGroup, retryTopics, stoppingToken), CancellationToken.None));
    }

    private async Task RunAsync(string groupId, IReadOnlyList<string> topics, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(groupId, topics, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Consumer group {Group} stopped unexpectedly; restarting", groupId);
                try
                {
                    await Task.Delay(ErrorDelay, time, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task ConsumeAsync(string groupId, IReadOnlyList<string> topics, CancellationToken ct)
    {
        // Only touched by this loop: rebalance callbacks run inside Consume().
        var paused = new Dictionary<TopicPartition, DateTimeOffset>();
        using var consumer = new ConsumerBuilder<string, byte[]>(BuildConfig(kafka.Value, groupId))
            .SetErrorHandler((_, e) => logger.LogDebug("Kafka consumer {Group} error {Code}: {Reason}", groupId, e.Code, e.Reason))
            .SetLogHandler((_, m) => logger.LogDebug("librdkafka {Facility}: {Message}", m.Facility, m.Message))
            .SetPartitionsRevokedHandler((_, partitions) => { foreach (var p in partitions) paused.Remove(p.TopicPartition); })
            .SetPartitionsLostHandler((_, partitions) => { foreach (var p in partitions) paused.Remove(p.TopicPartition); })
            .Build();
        consumer.Subscribe(topics);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ResumeDue(consumer, paused);

                ConsumeResult<string, byte[]>? result;
                try
                {
                    result = consumer.Consume(PollTimeout);
                }
                catch (ConsumeException ex) when (!ex.Error.IsFatal)
                {
                    logger.LogWarning("Consume failed for {Group}: {Reason}", groupId, ex.Error.Reason);
                    await Task.Delay(ErrorDelay, time, ct);
                    continue;
                }

                if (result?.Message is null) continue;
                var message = ToInbound(result);

                if (DueAt(message) is { } due && due > time.GetUtcNow())
                {
                    consumer.Pause([result.TopicPartition]);
                    consumer.Seek(result.TopicPartitionOffset);
                    paused[result.TopicPartition] = due;
                    continue;
                }

                try
                {
                    await processor.ProcessAsync(message, ct);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Neither handled nor parked on a retry or DLQ topic: do not commit, read the same offset again.
                    logger.LogError(ex, "Could not finish {Topic}[{Partition}]@{Offset}; it will be redelivered",
                        message.Topic, message.Partition, message.Offset);
                    consumer.Seek(result.TopicPartitionOffset);
                    await Task.Delay(ErrorDelay, time, ct);
                    continue;
                }

                try
                {
                    consumer.Commit(result);
                }
                catch (KafkaException ex)
                {
                    // For example after a rebalance. The message comes back and the inbox ignores it.
                    logger.LogWarning("Offset commit failed for {Group}: {Reason}", groupId, ex.Error.Reason);
                }
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    private void ResumeDue(IConsumer<string, byte[]> consumer, Dictionary<TopicPartition, DateTimeOffset> paused)
    {
        if (paused.Count == 0) return;
        var now = time.GetUtcNow();
        foreach (var partition in paused.Where(p => p.Value <= now).Select(p => p.Key).ToList())
        {
            consumer.Resume([partition]);
            paused.Remove(partition);
        }
    }

    /// <summary>When a retry copy meant for this consumer may be processed; null means now.</summary>
    private DateTimeOffset? DueAt(InboundMessage message)
    {
        var topic = message.Headers.GetValueOrDefault(MessageHeaders.OriginalTopic);
        if (topic is null || message.Topic != KafkaConsumerOptions.RetryTopic(topic)) return null;
        if (message.Headers.GetValueOrDefault(MessageHeaders.Consumer) != options.Name) return null;
        return DateTimeOffset.TryParse(message.Headers.GetValueOrDefault(MessageHeaders.RetryNotBefore), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var due)
            ? due
            : null;
    }

    private static InboundMessage ToInbound(ConsumeResult<string, byte[]> result)
    {
        var headers = new Dictionary<string, string>();
        if (result.Message.Headers is { } source)
            foreach (var header in source)
                headers[header.Key] = header.GetValueBytes() is { } bytes ? Encoding.UTF8.GetString(bytes) : string.Empty;

        return new InboundMessage(
            result.Topic, result.Partition.Value, result.Offset.Value, result.Message.Key, result.Message.Value, headers);
    }
}
