using System.Text;
using BuildingBlocks.Messaging.Consumers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BuildingBlocks.Messaging.Tests;

public sealed class MessageProcessorTests : IDisposable
{
    private const string Topic = "test.thing-events";
    private const string EventType = "test.thing-happened.v1";

    private readonly Script _script = new();
    private readonly FakeProducer _producer = new();
    private readonly KafkaConsumerOptions _options = new()
    {
        Name = "search",
        InProcessRetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
    };
    private readonly ServiceProvider _services;
    private readonly MessageProcessor _processor;

    public MessageProcessorTests()
    {
        _options.Handlers.Add(EventType, typeof(ScriptedHandler));
        _services = Make.Services(s => s.AddSingleton(_script).AddSingleton<IInboxStore, FakeInbox>().AddScoped<ScriptedHandler>());
        _processor = new MessageProcessor(_options, _services.GetRequiredService<IServiceScopeFactory>(), _producer, TimeProvider.System,
            _services.GetRequiredService<MessagingMetrics>(), NullLogger.Instance);
    }

    public void Dispose() => _services.Dispose();

    private static InboundMessage Message(
        byte[]? value = null, string topic = Topic, Dictionary<string, string>? headers = null) =>
        new(topic, 2, 41, "key-1", value ?? Make.Envelope(EventType).Serialize(), headers ?? []);

    private static Dictionary<string, string> RetryHeaders(string consumer, int round = 1) => new()
    {
        [MessageHeaders.OriginalTopic] = Topic,
        [MessageHeaders.Consumer] = consumer,
        [MessageHeaders.RetryRound] = round.ToString(),
    };

    [Fact]
    public void Defaults_FollowDocs04()
    {
        var options = new KafkaConsumerOptions { Name = "x" };

        options.InProcessRetryDelays.Should().Equal(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2));
        options.RetryTopicDelay.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task SameMessageTwice_IsHandledOnce()
    {
        var message = Message();

        (await _processor.ProcessAsync(message, default)).Should().Be(MessageOutcome.Handled);
        (await _processor.ProcessAsync(message, default)).Should().Be(MessageOutcome.Duplicate);

        _script.Calls.Should().Be(1);
    }

    [Fact]
    public async Task UnhandledEventType_IsSkipped()
    {
        var outcome = await _processor.ProcessAsync(Message(Make.Envelope("test.other.v1").Serialize()), default);

        outcome.Should().Be(MessageOutcome.Ignored);
        _producer.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task TransientFailure_RecoversWithinTheInProcessRetries()
    {
        _script.Throw = call => call <= 3 ? new TimeoutException("db") : null;

        (await _processor.ProcessAsync(Message(), default)).Should().Be(MessageOutcome.Handled);

        _script.Calls.Should().Be(4);
        _producer.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task TransientFailure_AfterThreeRetries_GoesToTheRetryTopic()
    {
        _script.Throw = _ => new TimeoutException("db");
        var message = Message();

        (await _processor.ProcessAsync(message, default)).Should().Be(MessageOutcome.SentToRetry);

        _script.Calls.Should().Be(4);
        var sent = _producer.Sent.Should().ContainSingle().Subject;
        sent.Topic.Should().Be(Topic + ".retry.1m");
        sent.Key.Should().Be("key-1");
        sent.Value.Should().Equal(message.Value);
        sent.Headers.Should().Contain(MessageHeaders.Consumer, "search")
            .And.Contain(MessageHeaders.OriginalTopic, Topic)
            .And.Contain(MessageHeaders.OriginalOffset, "41")
            .And.Contain(MessageHeaders.RetryRound, "1")
            .And.ContainKey(MessageHeaders.RetryNotBefore);
    }

    [Fact]
    public async Task TransientFailure_OnTheRetryTopic_EndsInTheDeadLetterTopic()
    {
        _script.Throw = _ => new TimeoutException("db");

        var outcome = await _processor.ProcessAsync(Message(topic: Topic + ".retry.1m", headers: RetryHeaders("search")), default);

        outcome.Should().Be(MessageOutcome.DeadLettered);
        var sent = _producer.Sent.Should().ContainSingle().Subject;
        sent.Topic.Should().Be(Topic + ".dlq");
        sent.Headers.Should().Contain(MessageHeaders.ErrorKind, "transient-exhausted")
            .And.Contain(MessageHeaders.ErrorType, nameof(TimeoutException))
            .And.Contain(MessageHeaders.ErrorMessage, "db")
            .And.NotContainKey(MessageHeaders.RetryNotBefore);
    }

    [Fact]
    public async Task RetryCopyOfAnotherConsumer_IsSkipped()
    {
        var outcome = await _processor.ProcessAsync(Message(topic: Topic + ".retry.1m", headers: RetryHeaders("analytics")), default);

        outcome.Should().Be(MessageOutcome.Ignored);
        _script.Calls.Should().Be(0);
    }

    [Fact]
    public async Task InvalidEnvelope_GoesStraightToTheDeadLetterTopic()
    {
        var outcome = await _processor.ProcessAsync(Message(Encoding.UTF8.GetBytes("garbage")), default);

        outcome.Should().Be(MessageOutcome.DeadLettered);
        _script.Calls.Should().Be(0);
        var sent = _producer.Sent.Should().ContainSingle().Subject;
        sent.Topic.Should().Be(Topic + ".dlq");
        sent.Value.Should().Equal(Encoding.UTF8.GetBytes("garbage"));
        sent.Headers.Should().Contain(MessageHeaders.ErrorKind, "poison");
    }

    [Fact]
    public async Task ValidationFailureInTheHandler_IsNotRetried()
    {
        _script.Throw = _ => new PoisonMessageException("quantity must be positive");

        (await _processor.ProcessAsync(Message(), default)).Should().Be(MessageOutcome.DeadLettered);

        _script.Calls.Should().Be(1);
        _producer.Sent.Single().Topic.Should().Be(Topic + ".dlq");
    }

    [Fact]
    public async Task WhenTheDeadLetterPublishFails_ItThrows_SoTheOffsetIsNotCommitted()
    {
        _producer.Fails = _ => true;

        var process = () => _processor.ProcessAsync(Message(Encoding.UTF8.GetBytes("garbage")), default);

        await process.Should().ThrowAsync<InvalidOperationException>();
    }
}
