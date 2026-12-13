using System.Globalization;
using BuildingBlocks.Messaging.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Messaging.Consumers;

/// <summary>
/// The error handling of docs/04 section 3.4 for one message. Returning means the offset may be committed. Throwing (shutdown, or
/// the retry/DLQ publish itself failed) means it must not.
/// </summary>
public sealed class MessageProcessor(
    KafkaConsumerOptions options, IServiceScopeFactory scopes, IKafkaProducer producer, TimeProvider time, MessagingMetrics metrics,
    ILogger logger)
{
    private const int MaxErrorLength = 500;

    public async Task<MessageOutcome> ProcessAsync(InboundMessage message, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var topic = message.Headers.GetValueOrDefault(MessageHeaders.OriginalTopic) ?? message.Topic;

        // A retry copy belongs to the group that failed; the other groups sharing the retry topic skip it.
        if (message.Topic == KafkaConsumerOptions.RetryTopic(topic)
            && message.Headers.GetValueOrDefault(MessageHeaders.Consumer) != options.Name)
            return MessageOutcome.Ignored;

        // A replayed DLQ message carries the original-topic header too; treat it as a fresh delivery of that topic.
        var outcome = await HandleAsync(message, topic, ct);
        metrics.Consumed(topic, Label(outcome), time.GetElapsedTime(started));
        return outcome;
    }

    private async Task<MessageOutcome> HandleAsync(InboundMessage message, string topic, CancellationToken ct)
    {
        EventEnvelope envelope;
        try
        {
            envelope = EventEnvelope.Parse(message.Value ?? []);
        }
        catch (PoisonMessageException ex)
        {
            return await DeadLetterAsync(message, topic, ex, "poison", ct);
        }

        if (!options.Handlers.TryGetValue(envelope.Type, out var handlerType)) return MessageOutcome.Ignored;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // A new scope per attempt: a failed attempt must not leave tracked changes behind.
                await using var scope = scopes.CreateAsyncScope();
                var inbox = scope.ServiceProvider.GetRequiredService<IInboxStore>();
                var handler = (IEventHandler)scope.ServiceProvider.GetRequiredService(handlerType);
                var ran = await inbox.ExecuteOnceAsync(envelope.Id, options.Name, c => handler.HandleAsync(envelope, c), ct);
                return ran ? MessageOutcome.Handled : MessageOutcome.Duplicate;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (PoisonMessageException ex)
            {
                return await DeadLetterAsync(message, topic, ex, "poison", ct);
            }
            catch (Exception ex) when (attempt < options.InProcessRetryDelays.Count)
            {
                logger.LogWarning("Handling {MessageId} ({EventType}) failed with {ErrorType}; retry {Retry} of {Max}",
                    envelope.Id, envelope.Type, ex.GetType().Name, attempt + 1, options.InProcessRetryDelays.Count);
                await Task.Delay(options.InProcessRetryDelays[attempt], time, ct);
            }
            catch (Exception ex)
            {
                var round = int.TryParse(message.Headers.GetValueOrDefault(MessageHeaders.RetryRound), CultureInfo.InvariantCulture,
                    out var parsed) ? parsed : 0;
                if (message.Topic == topic) round = 0; // a fresh (or replayed) delivery starts over
                if (round >= options.RetryTopicRounds) return await DeadLetterAsync(message, topic, ex, "transient-exhausted", ct);

                var headers = FailureHeaders(message, topic, ex, "transient");
                headers[MessageHeaders.RetryRound] = (round + 1).ToString(CultureInfo.InvariantCulture);
                headers[MessageHeaders.RetryNotBefore] = (time.GetUtcNow() + options.RetryTopicDelay).ToString("O", CultureInfo.InvariantCulture);
                await producer.ProduceAsync(new KafkaMessage(KafkaConsumerOptions.RetryTopic(topic), message.Key, message.Value, headers), ct);
                logger.LogError(ex, "Message {MessageId} ({EventType}) moved to the retry topic of {Topic}", envelope.Id, envelope.Type, topic);
                return MessageOutcome.SentToRetry;
            }
        }
    }

    private async Task<MessageOutcome> DeadLetterAsync(InboundMessage message, string topic, Exception ex, string kind, CancellationToken ct)
    {
        var headers = FailureHeaders(message, topic, ex, kind);
        headers.Remove(MessageHeaders.RetryNotBefore);
        await producer.ProduceAsync(new KafkaMessage(KafkaConsumerOptions.DeadLetterTopic(topic), message.Key, message.Value, headers), ct);
        // Position only: the content of a bad message is unknown and may be sensitive.
        logger.LogError("Message at {Topic}[{Partition}]@{Offset} sent to the DLQ ({Kind}, {ErrorType})",
            message.Topic, message.Partition, message.Offset, kind, ex.GetType().Name);
        return MessageOutcome.DeadLettered;
    }

    private Dictionary<string, string> FailureHeaders(InboundMessage message, string topic, Exception ex, string kind)
    {
        var headers = new Dictionary<string, string>(message.Headers);
        // Keep the position of the very first delivery.
        headers.TryAdd(MessageHeaders.OriginalPartition, message.Partition.ToString(CultureInfo.InvariantCulture));
        headers.TryAdd(MessageHeaders.OriginalOffset, message.Offset.ToString(CultureInfo.InvariantCulture));
        headers[MessageHeaders.OriginalTopic] = topic;
        headers[MessageHeaders.Consumer] = options.Name;
        headers[MessageHeaders.ErrorKind] = kind;
        headers[MessageHeaders.ErrorType] = ex.GetType().Name;
        headers[MessageHeaders.ErrorMessage] = ex.Message.Length > MaxErrorLength ? ex.Message[..MaxErrorLength] : ex.Message;
        headers[MessageHeaders.FailedAt] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        return headers;
    }

    private static string Label(MessageOutcome outcome) => outcome switch
    {
        MessageOutcome.Handled => "success",
        MessageOutcome.Duplicate => "duplicate",
        MessageOutcome.Ignored => "ignored",
        MessageOutcome.SentToRetry => "retry",
        _ => "dead_letter",
    };
}
