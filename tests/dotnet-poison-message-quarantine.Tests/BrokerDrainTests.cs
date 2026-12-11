namespace PoisonMessageQuarantine.Tests;

public class BrokerDrainTests
{
    private static MessageEnvelope Envelope(string id) => MessageEnvelope.FromText(id, "orders", "{}");

    [Fact]
    public async Task HandlerException_RequeuesMessageAndRethrows()
    {
        var broker = new InMemoryBroker();
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler =
            (_, _) => throw new InvalidOperationException("boom");
        broker.Publish("orders", Envelope("m1"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.DrainAsync("orders", handler));

        Assert.Equal(1, broker.Count("orders"));
        Assert.Equal(0, broker.InFlightCount);
    }

    [Fact]
    public async Task HandlerCancellation_RequeuesMessageWithoutIncrementingAttempt()
    {
        var broker = new InMemoryBroker();
        using var cts = new CancellationTokenSource();
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler = (_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };
        broker.Publish("orders", Envelope("m1"));

        await Assert.ThrowsAsync<OperationCanceledException>(() => broker.DrainAsync("orders", handler, cts.Token));

        Assert.Equal(1, broker.Count("orders"));
        Assert.Equal(0, broker.InFlightCount);
        Assert.True(broker.TryReceive("orders", out var envelope));
        Assert.Equal(1, envelope!.DeliveryAttempt);
    }

    [Fact]
    public async Task PreCancelledToken_ThrowsWithoutTakingMessage()
    {
        var broker = new InMemoryBroker();
        var handlerCalls = 0;
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler = (_, _) =>
        {
            handlerCalls++;
            return Task.FromResult(new ConsumeResult(ConsumeOutcome.Succeeded, 1));
        };
        broker.Publish("orders", Envelope("m1"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => broker.DrainAsync("orders", handler, cts.Token));

        Assert.Equal(0, handlerCalls);
        Assert.Equal(1, broker.Count("orders"));
        Assert.Equal(0, broker.InFlightCount);
    }
}
