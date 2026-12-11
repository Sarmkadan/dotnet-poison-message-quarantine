using Microsoft.Extensions.Time.Testing;

namespace PoisonMessageQuarantine.Tests;

public class RetryDelayTests
{
    private static MessageEnvelope Envelope(string id) =>
        MessageEnvelope.FromText(id, "orders", "{}", new Dictionary<string, string>());

    private static MessageEnvelope EnvelopeAt(string id, int deliveryAttempt) =>
        MessageEnvelope.FromText(id, "orders", "{}", new Dictionary<string, string>(), deliveryAttempt);

    private static async Task WaitUntil(Func<bool> condition)
    {
        // Real-time polling only waits for the test's own continuations; the retry timing itself is driven by the fake clock.
        for (var i = 0; i < 5000 && !condition(); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1));
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task TransientFailures_RetryDelayReceivesAttemptNumbersAndRetryWaitsForClock()
    {
        using var db = new TempDatabase();
        var clock = new FakeTimeProvider(Samples.T0);
        var calls = 0;
        var delays = new List<int>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            return calls <= 3 ? throw new TimeoutException() : Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            TimeProvider = clock,
            RetryDelay = n =>
            {
                delays.Add(n);
                return TimeSpan.FromSeconds(n);
            },
        });

        var pending = wrapped(Envelope("m1"), CancellationToken.None);

        for (var n = 1; n <= 3; n++)
        {
            await WaitUntil(() => delays.Count == n);
            Assert.Equal(n, calls);

            clock.Advance(TimeSpan.FromSeconds(n) - TimeSpan.FromTicks(1));
            await Task.Delay(TimeSpan.FromMilliseconds(20));
            Assert.Equal(n, calls);

            clock.Advance(TimeSpan.FromTicks(1));
        }

        await WaitUntil(() => pending.IsCompleted);
        var result = await pending;

        Assert.Equal(new List<int> { 1, 2, 3 }, delays);
        Assert.Equal(4, calls);
        Assert.Equal(ConsumeOutcome.Succeeded, result.Outcome);
        Assert.Equal(4, result.Attempts);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public async Task NonPositiveRetryDelay_SkipsWaitWithoutThrowing(long ticks)
    {
        using var db = new TempDatabase();
        var clock = new FakeTimeProvider(Samples.T0);
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            throw new TimeoutException();
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = FailureClassifier.CreateDefault(3),
            TimeProvider = clock,
            RetryDelay = _ => TimeSpan.FromTicks(ticks),
        });

        // The fake clock is never advanced, so completing here proves no delay was awaited.
        var result = await wrapped(Envelope("m1"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(FailureKind.Poison, result.Kind);
        Assert.Equal(3, calls);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(Samples.T0, clock.GetUtcNow());
    }

    [Fact]
    public async Task CancellationDuringRetryDelay_ThrowsAndStoresNothing()
    {
        using var db = new TempDatabase();
        var clock = new FakeTimeProvider(Samples.T0);
        using var cts = new CancellationTokenSource();
        var delayRequested = false;
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            throw new TimeoutException();
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            TimeProvider = clock,
            RetryDelay = _ =>
            {
                delayRequested = true;
                return TimeSpan.FromMinutes(1);
            },
        });

        var pending = wrapped(Envelope("m1"), cts.Token);
        await WaitUntil(() => delayRequested);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, calls);
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task IncomingAttemptFour_FirstTransientRetryIsAttemptFiveThenPoison()
    {
        using var db = new TempDatabase();
        var calls = 0;
        var delays = new List<int>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            throw new TimeoutException();
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = FailureClassifier.CreateDefault(5),
            RetryDelay = n =>
            {
                delays.Add(n);
                return TimeSpan.Zero;
            },
        });

        var result = await wrapped(EnvelopeAt("m1", 4), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(FailureKind.Poison, result.Kind);
        Assert.Equal(2, calls);
        Assert.Equal(5, result.Attempts);
        Assert.Equal(new List<int> { 4 }, delays);
        Assert.Equal(5, (await db.Store.GetAsync("m1", "orders"))!.Attempts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task NonPositiveDeliveryAttempt_FirstTransientRetryIsAttemptTwo(int deliveryAttempt)
    {
        using var db = new TempDatabase();
        var calls = 0;
        var delays = new List<int>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            return calls == 1 ? throw new TimeoutException() : Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = FailureClassifier.CreateDefault(5),
            RetryDelay = n =>
            {
                delays.Add(n);
                return TimeSpan.Zero;
            },
        });

        var result = await wrapped(EnvelopeAt("m1", deliveryAttempt), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(new List<int> { 1 }, delays);
    }

    [Fact]
    public async Task QuarantinedMessage_FirstSeenIsFirstFailureAndLastSeenIsQuarantineTime()
    {
        using var db = new TempDatabase();
        var clock = new FakeTimeProvider(Samples.T0);
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            clock.Advance(TimeSpan.FromMinutes(1));
            throw new TimeoutException("broker slow");
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = FailureClassifier.CreateDefault(3),
            TimeProvider = clock,
        });

        var result = await wrapped(Envelope("m1"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(3, calls);
        var stored = await db.Store.GetAsync("m1", "orders");
        Assert.Equal(Samples.T0.AddMinutes(1), stored!.FirstSeen);
        Assert.Equal(Samples.T0.AddMinutes(3), stored.LastSeen);
    }
}
