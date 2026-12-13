using BuildingBlocks.Messaging.Consumers;
using BuildingBlocks.Messaging.Kafka;
using BuildingBlocks.Messaging.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;

namespace BuildingBlocks.Messaging;

public static class MessagingExtensions
{
    private static readonly double[] DurationBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30];

    /// <summary>
    /// Kafka options, producer and metrics (exported through the service's OpenTelemetry meter provider). No health check on purpose:
    /// a broker outage must not take a service out of rotation, the outbox holds its events.
    /// </summary>
    public static IServiceCollection AddKafkaMessaging(this IServiceCollection services, IConfiguration config)
    {
        if (services.Any(d => d.ServiceType == typeof(MessagingMetrics))) return services;

        services.AddOptions<KafkaOptions>().Bind(config.GetSection(KafkaOptions.Section))
            .Validate(o => o.MessageTimeoutMs >= 1000, "Kafka:MessageTimeoutMs must be at least 1000.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.AddSingleton<MessagingMetrics>();
        services.TryAddSingleton<IKafkaProducer, KafkaProducer>();
        services.ConfigureOpenTelemetryMeterProvider(m => m
            .AddMeter(MessagingMetrics.MeterName)
            .AddView(MessagingMetrics.OutboxPublishDurationName, new ExplicitBucketHistogramConfiguration { Boundaries = DurationBuckets })
            .AddView(MessagingMetrics.HandleDurationName, new ExplicitBucketHistogramConfiguration { Boundaries = DurationBuckets }));
        return services;
    }

    /// <summary>Relays the <c>outbox_messages</c> table of a MySQL service to Kafka and cleans it up.</summary>
    public static IServiceCollection AddMySqlOutboxRelay<TContext>(this IServiceCollection services, IConfiguration config, string source)
        where TContext : DbContext
    {
        services.AddOutboxRelay(config, source);
        services.AddScoped<IOutboxStore, EfMySqlOutboxStore<TContext>>();
        return services;
    }

    /// <summary>The relay itself, without a store. The caller registers the <see cref="IOutboxStore"/> of its database.</summary>
    public static IServiceCollection AddOutboxRelay(this IServiceCollection services, IConfiguration config, string source)
    {
        services.AddKafkaMessaging(config);
        services.AddOptions<OutboxOptions>()
            .Configure(o => o.Source = source)
            .Bind(config.GetSection(OutboxOptions.Section))
            .Validate(IsValid, "Invalid Outbox options.")
            .ValidateOnStart();
        services.AddSingleton<OutboxPublisher>();
        services.AddHostedService<OutboxRelay>();
        services.AddHostedService<OutboxMaintenance>();
        return services;
    }

    /// <summary>The inbox of a MySQL service.</summary>
    public static IServiceCollection AddMySqlInbox<TContext>(this IServiceCollection services) where TContext : DbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IInboxStore, EfInboxStore<TContext>>();
        return services;
    }

    /// <summary>An idempotent Kafka consumer. The service must also register an <see cref="IInboxStore"/>.</summary>
    public static IServiceCollection AddKafkaConsumer(
        this IServiceCollection services, IConfiguration config, string name, Action<KafkaConsumerBuilder> configure)
    {
        services.AddKafkaMessaging(config);
        var options = new KafkaConsumerOptions { Name = name };
        configure(new KafkaConsumerBuilder(services, options));
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || options.Topics.Count == 0 || options.Handlers.Count == 0)
            throw new InvalidOperationException("A Kafka consumer needs a name (max 100 characters), at least one topic and one handler.");

        services.AddSingleton<IHostedService>(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger($"Kafka.Consumer.{name}");
            var time = sp.GetRequiredService<TimeProvider>();
            var processor = new MessageProcessor(options, sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IKafkaProducer>(), time, sp.GetRequiredService<MessagingMetrics>(), logger);
            return new KafkaConsumerService(options, processor, sp.GetRequiredService<IOptions<KafkaOptions>>(), time, logger);
        });
        return services;
    }

    private static bool IsValid(OutboxOptions o) =>
        o.Source.Length > 0 && o.PollIntervalMs > 0 && o.BatchSize is > 0 and <= 1000 && o.InitialBackoffMs > 0
        && o.MaxBackoffMs >= o.InitialBackoffMs && o.RetentionDays > 0 && o.CleanupIntervalMinutes > 0 && o.PendingCountIntervalMs > 0;
}

public sealed class KafkaConsumerBuilder(IServiceCollection services, KafkaConsumerOptions options)
{
    public KafkaConsumerOptions Options => options;

    public KafkaConsumerBuilder Subscribe(params string[] topics)
    {
        options.Topics.AddRange(topics);
        return this;
    }

    public KafkaConsumerBuilder Handle<THandler>(string eventType) where THandler : class, IEventHandler
    {
        options.Handlers.Add(eventType, typeof(THandler));
        services.TryAddScoped<THandler>();
        return this;
    }
}
