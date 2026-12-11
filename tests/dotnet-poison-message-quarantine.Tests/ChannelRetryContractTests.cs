using System.Threading.Channels;

namespace PoisonMessageQuarantine.Tests;

public class ChannelRetryContractTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    private static MessageEnvelope Envelope(string id, string payload = "{}") =>
        MessageEnvelope.FromText(id, "orders", payload, new Dictionary<string, string> { ["tenant"] = "t1" });

    [Fact]
    public async Task Retry_WithoutRetryWriter_CountsAsRetriedAndDropsMessage()
    {
        // Data-loss contract, deliberately pinned: with no retryWriter a Retry outcome is only counted and the message
        // is gone. Callers that need redelivery must supply a retryWriter; changing this must be a conscious decision.
        using var db = new TempDatabase();
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new TimeoutException();
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });
        await input.Writer.WriteAsync(Envelope("m1"));
        input.Writer.Complete();

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped);

        Assert.Equal(new ConsumerStats(0, 1, 0), stats);
        Assert.False(input.Reader.TryRead(out _));
        Assert.True(input.Reader.Completion.IsCompleted);
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task Retry_SameUnboundedChannel_RedeliversUntilSuccessWithIncrementingDeliveryAttempt()
    {
        using var db = new TempDatabase();
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var attempts = new List<int>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
        {
            attempts.Add(env.DeliveryAttempt);
            if (attempts.Count < 3)
            {
                throw new TimeoutException();
            }

            input.Writer.Complete();
            return Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });
        await input.Writer.WriteAsync(Envelope("m1"));

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped, input.Writer);

        Assert.Equal(new ConsumerStats(1, 2, 0), stats);
        Assert.Equal(new List<int> { 1, 2, 3 }, attempts);
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task BoundedRetryChannelFull_DropsRetryInsteadOfWaiting()
    {
        // A bounded input channel reused as the retry channel is fed by the only reader. When it is full, waiting for
        // space would block the reader forever, so the retry is dropped (still counted as retried) and reading continues.
        using var db = new TempDatabase();
        var input = Channel.CreateBounded<IMessageEnvelope>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.Wait });
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
        {
            if (env.MessageId == "forever")
            {
                throw new TimeoutException();
            }

            input.Writer.TryComplete();
            return Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });
        await input.Writer.WriteAsync(Envelope("forever"));
        var second = input.Writer.WriteAsync(Envelope("other")).AsTask();

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped, input.Writer)
            .WaitAsync(HangGuard);

        Assert.Equal(new ConsumerStats(1, 1, 0), stats);
        await second.WaitAsync(HangGuard);
        Assert.False(input.Reader.TryRead(out _));
    }

    [Fact]
    public async Task CompletedRetryWriter_ThrowsChannelClosedExceptionInsteadOfHanging()
    {
        using var db = new TempDatabase();
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var retries = Channel.CreateUnbounded<IMessageEnvelope>();
        retries.Writer.Complete();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new TimeoutException();
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });
        await input.Writer.WriteAsync(Envelope("m1"));
        input.Writer.Complete();

        await Assert.ThrowsAsync<ChannelClosedException>(() =>
            ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped, retries.Writer).WaitAsync(HangGuard));
    }

    [Fact]
    public async Task CancelWhileBlockedOnEmptyChannel_ThrowsAndKeepsEarlierCounts()
    {
        using var db = new TempDatabase();
        using var cts = new CancellationTokenSource();
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var processed = 0;
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            processed++;
            if (processed == 2)
            {
                secondDone.SetResult();
            }

            return Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store));
        await input.Writer.WriteAsync(Envelope("a"));
        await input.Writer.WriteAsync(Envelope("b"));

        var run = ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped, cancellationToken: cts.Token);
        await secondDone.Task.WaitAsync(HangGuard);
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(HangGuard));
        Assert.Equal(2, processed);
    }

    [Fact]
    public async Task Retried_EnvelopeKeepsHeadersAndPayloadOfOriginal()
    {
        using var db = new TempDatabase();
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var retries = Channel.CreateUnbounded<IMessageEnvelope>();
        var original = Envelope("m1", "{\"id\":42,\"text\":\"héllo\"}");
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new TimeoutException();
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });
        await input.Writer.WriteAsync(original);
        input.Writer.Complete();

        await ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped, retries.Writer);

        Assert.True(retries.Reader.TryRead(out var retried));
        Assert.Equal(original.MessageId, retried.MessageId);
        Assert.Equal(original.Source, retried.Source);
        Assert.Equal(original.Payload.ToArray(), retried.Payload.ToArray());
        Assert.Equal(original.Headers.OrderBy(p => p.Key), retried.Headers.OrderBy(p => p.Key));
        Assert.Equal(2, retried.DeliveryAttempt);
    }
}
