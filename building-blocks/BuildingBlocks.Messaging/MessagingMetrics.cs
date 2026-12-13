using System.Diagnostics.Metrics;

namespace BuildingBlocks.Messaging;

/// <summary>
/// Outbox and consumer metrics. The Prometheus names are the instrument names, except that the exporter appends "_total" to
/// counters that do not already end with it. No label ever carries an id.
/// </summary>
public sealed class MessagingMetrics
{
    public const string MeterName = "StackShop.Messaging";
    public const string OutboxPublishDurationName = "outbox_publish_duration_seconds";
    public const string HandleDurationName = "stackshop_message_handle_duration_seconds";

    private readonly Histogram<double> _publishDuration;
    private readonly Counter<long> _publishFailures;
    private readonly Counter<long> _consumed;
    private readonly Histogram<double> _handleDuration;
    private long _pending = -1;

    public MessagingMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);
        meter.CreateObservableGauge("outbox_pending_messages", ObservePending, description: "Outbox rows not yet published");
        _publishDuration = meter.CreateHistogram<double>(OutboxPublishDurationName, description: "Time from produce to delivery report (or failure)");
        _publishFailures = meter.CreateCounter<long>("outbox_publish_failures_total", description: "Failed outbox publish attempts");
        _consumed = meter.CreateCounter<long>("stackshop_messages_consumed", description: "Consumed messages by outcome");
        _handleDuration = meter.CreateHistogram<double>(HandleDurationName, description: "Time to handle one consumed message");
        _publishFailures.Add(0); // export the series from the start so rate() works before the first failure
    }

    /// <summary>Null means "unknown" (database unreachable): the gauge is then not reported instead of showing a stale value.</summary>
    public void SetPending(long? pending) => Interlocked.Exchange(ref _pending, pending ?? -1);

    public void PublishSucceeded(TimeSpan duration) => _publishDuration.Record(duration.TotalSeconds);

    public void PublishFailed(TimeSpan duration)
    {
        _publishDuration.Record(duration.TotalSeconds);
        _publishFailures.Add(1);
    }

    public void Consumed(string topic, string outcome, TimeSpan duration)
    {
        var broker = new KeyValuePair<string, object?>("broker", "kafka");
        var topicTag = new KeyValuePair<string, object?>("topic", topic);
        _consumed.Add(1, broker, topicTag, new KeyValuePair<string, object?>("outcome", outcome));
        _handleDuration.Record(duration.TotalSeconds, broker, topicTag);
    }

    private IEnumerable<Measurement<long>> ObservePending()
    {
        var value = Interlocked.Read(ref _pending);
        return value < 0 ? [] : [new Measurement<long>(value)];
    }
}
