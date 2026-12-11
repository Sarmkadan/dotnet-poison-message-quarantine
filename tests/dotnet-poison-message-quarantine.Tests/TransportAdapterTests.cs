using System.Text;
using System.Threading.Channels;
using PoisonMessageQuarantine;

namespace PoisonMessageQuarantine.Tests;

public class TransportAdapterTests
{
    private static MessageEnvelope Envelope(string id, string payload = "{}") => MessageEnvelope.FromText(id, "orders", payload);

    private static Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> Always(ConsumeOutcome outcome, int attempts = 1) =>
        (_, _) => Task.FromResult(new ConsumeResult(outcome, attempts));

    [Fact]
    public async Task Channel_CompletedEmpty_ReturnsZeroStats()
    {
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        input.Writer.Complete();

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, Always(ConsumeOutcome.Succeeded));

        Assert.Equal(new ConsumerStats(0, 0, 0), stats);
    }

    [Fact]
    public async Task Channel_RetryWithoutWriter_IsCountedAndDropped()
    {
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        await input.Writer.WriteAsync(Envelope("a"));
        await input.Writer.WriteAsync(Envelope("b"));
        await input.Writer.WriteAsync(Envelope("c"));
        input.Writer.Complete();

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, Always(ConsumeOutcome.Retry, 2));

        Assert.Equal(new ConsumerStats(0, 3, 0), stats);
    }

    [Fact]
    public async Task Channel_RetryEnvelope_PreservesIdSourcePayloadHeaders()
    {
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var retries = Channel.CreateUnbounded<IMessageEnvelope>();
        var payloadBytes = Encoding.UTF8.GetBytes("{\"orderId\":42}");
        var original = new MessageEnvelope("m-1", "orders", payloadBytes, new Dictionary<string, string> { ["tenant"] = "t1" });
        await input.Writer.WriteAsync(original);
        input.Writer.Complete();

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, Always(ConsumeOutcome.Retry, 4), retries.Writer);

        Assert.Equal(new ConsumerStats(0, 1, 0), stats);
        Assert.True(retries.Reader.TryRead(out var retried));
        Assert.Equal("m-1", retried.MessageId);
        Assert.Equal("orders", retried.Source);
        Assert.Equal(payloadBytes, retried.Payload.ToArray());
        Assert.Equal("t1", retried.Headers["tenant"]);
        Assert.Equal(5, retried.DeliveryAttempt);
        Assert.False(retries.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Channel_MixedOutcomes_AreCountedSeparately()
    {
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var outcomes = new Queue<ConsumeOutcome>(
        [
            ConsumeOutcome.Succeeded,
            ConsumeOutcome.Quarantined,
            ConsumeOutcome.Retry,
            ConsumeOutcome.Quarantined,
            ConsumeOutcome.Succeeded,
            ConsumeOutcome.Quarantined,
        ]);
        for (var i = 0; i < outcomes.Count; i++)
        {
            await input.Writer.WriteAsync(Envelope($"m{i}"));
        }
        input.Writer.Complete();
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler =
            (_, _) => Task.FromResult(new ConsumeResult(outcomes.Dequeue(), 1));

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, handler);

        Assert.Equal(new ConsumerStats(2, 1, 3), stats);
    }

    [Fact]
    public async Task Channel_NullReaderOrHandler_Throws()
    {
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        input.Writer.Complete();

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ChannelQuarantineConsumer.RunAsync(null!, Always(ConsumeOutcome.Succeeded)));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ChannelQuarantineConsumer.RunAsync(input.Reader, null!));
    }

    [Fact]
    public async Task Channel_CancelledWhileWaiting_ThrowsOperationCanceled()
    {
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChannelQuarantineConsumer.RunAsync(input.Reader, Always(ConsumeOutcome.Succeeded), null, cts.Token));
    }

    [Fact]
    public async Task Channel_ProcessesInFifoOrder()
    {
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        for (var i = 1; i <= 5; i++)
        {
            await input.Writer.WriteAsync(Envelope($"m{i}"));
        }
        input.Writer.Complete();
        var seen = new List<string>();
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler = (env, _) =>
        {
            seen.Add(env.MessageId);
            return Task.FromResult(new ConsumeResult(ConsumeOutcome.Succeeded, 1));
        };

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, handler);

        Assert.Equal(new ConsumerStats(5, 0, 0), stats);
        Assert.Equal(["m1", "m2", "m3", "m4", "m5"], seen);
    }

    [Fact]
    public void Broker_Publish_OverridesSourceWithQueueName()
    {
        var broker = new InMemoryBroker();
        broker.Publish("orders", MessageEnvelope.FromText("m1", "x", "{}"));

        Assert.True(broker.TryReceive("orders", out var envelope));
        Assert.Equal("orders", envelope!.Source);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(4, 4)]
    public void Broker_Publish_ClampsDeliveryAttemptToOne(int published, int expected)
    {
        var broker = new InMemoryBroker();
        broker.Publish("orders", MessageEnvelope.FromText("m1", "orders", "{}", deliveryAttempt: published));

        Assert.True(broker.TryReceive("orders", out var envelope));
        Assert.Equal(expected, envelope!.DeliveryAttempt);
    }

    [Fact]
    public void Broker_Publish_BlankQueueOrNullEnvelope_Throws()
    {
        var broker = new InMemoryBroker();
        var envelope = Envelope("m1");

        Assert.Throws<ArgumentException>(() => broker.Publish(" ", envelope));
        Assert.Throws<ArgumentNullException>(() => broker.Publish("orders", null!));
        Assert.Equal(0, broker.Count("orders"));
    }

    [Fact]
    public void Broker_ReceiveMovesMessageToInFlight()
    {
        var broker = new InMemoryBroker();
        broker.Publish("orders", Envelope("m1"));
        Assert.Equal(1, broker.Count("orders"));
        Assert.Equal(0, broker.InFlightCount);

        Assert.True(broker.TryReceive("orders", out _));

        Assert.Equal(0, broker.Count("orders"));
        Assert.Equal(1, broker.InFlightCount);
    }

    [Fact]
    public void Broker_AckUnknown_ReturnsFalse()
    {
        var broker = new InMemoryBroker();

        Assert.False(broker.Ack("orders", "missing"));
    }

    [Fact]
    public void Broker_NackUnknown_ReturnsFalse()
    {
        var broker = new InMemoryBroker();

        Assert.False(broker.Nack("orders", "missing"));
    }

    [Fact]
    public void Broker_Nack_RequeuesAtTailWithIncrementedAttempt()
    {
        var broker = new InMemoryBroker();
        broker.Publish("orders", Envelope("a"));
        broker.Publish("orders", Envelope("b"));
        Assert.True(broker.TryReceive("orders", out var first));
        Assert.Equal("a", first!.MessageId);

        Assert.True(broker.Nack("orders", "a"));

        Assert.Equal(2, broker.Count("orders"));
        Assert.Equal(0, broker.InFlightCount);
        Assert.True(broker.TryReceive("orders", out var second));
        Assert.Equal("b", second!.MessageId);
        Assert.True(broker.TryReceive("orders", out var third));
        Assert.Equal("a", third!.MessageId);
        Assert.Equal(2, third.DeliveryAttempt);
    }

    [Fact]
    public void Broker_QueuesAreIsolated()
    {
        var broker = new InMemoryBroker();
        broker.Publish("orders", Envelope("m1"));

        Assert.False(broker.TryReceive("billing", out var fromBilling));
        Assert.Null(fromBilling);
        Assert.Equal(0, broker.Count("billing"));
        Assert.Equal(1, broker.Count("orders"));
    }

    [Fact]
    public void Broker_TryReceiveEmpty_ReturnsFalseAndNull()
    {
        var broker = new InMemoryBroker();

        Assert.False(broker.TryReceive("orders", out var envelope));
        Assert.Null(envelope);
        Assert.Equal(0, broker.InFlightCount);
    }

    [Fact]
    public async Task Broker_Drain_EmptyQueue_ReturnsZeroStats()
    {
        var broker = new InMemoryBroker();

        var stats = await broker.DrainAsync("orders", Always(ConsumeOutcome.Succeeded));

        Assert.Equal(new ConsumerStats(0, 0, 0), stats);
    }

    [Fact]
    public async Task Broker_Drain_CountsOutcomes()
    {
        var broker = new InMemoryBroker();
        broker.Publish("orders", Envelope("ok1"));
        broker.Publish("orders", Envelope("bad"));
        broker.Publish("orders", Envelope("ok2"));
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler = (env, _) =>
            Task.FromResult(new ConsumeResult(env.MessageId == "bad" ? ConsumeOutcome.Quarantined : ConsumeOutcome.Succeeded, 1));

        var stats = await broker.DrainAsync("orders", handler);

        Assert.Equal(new ConsumerStats(2, 0, 1), stats);
        Assert.Equal(0, broker.InFlightCount);
        Assert.Equal(0, broker.Count("orders"));
    }
}
