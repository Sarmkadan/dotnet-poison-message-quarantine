using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;

namespace PoisonMessageQuarantine.Tests;

public class QuarantineConsumerTests
{
    private static readonly string[] RedeliveryOrder = ["bad#1", "good#1", "bad#2"];

    private static MessageEnvelope Envelope(string id, string payload = "{}") =>
        MessageEnvelope.FromText(id, "orders", payload, new Dictionary<string, string> { ["tenant"] = "t1" });

    [Fact]
    public async Task Success_ReturnsSucceededAndStoresNothing()
    {
        using var db = new TempDatabase();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => Task.CompletedTask;
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store));

        var result = await wrapped(Envelope("m1"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Succeeded, result.Outcome);
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task PermanentFailure_QuarantinesImmediatelyWithPayloadAndHeaders()
    {
        using var db = new TempDatabase();
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
        {
            calls++;
            JsonDocument.Parse(env.Payload);
            return Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store));

        var result = await wrapped(Envelope("m1", "{not json"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(FailureKind.Permanent, result.Kind);
        Assert.Equal(1, calls);
        var stored = await db.Store.GetAsync("m1", "orders");
        Assert.Equal("{not json", stored!.PayloadText);
        Assert.Equal("t1", stored.Headers["tenant"]);
        Assert.Equal(result.Fingerprint, stored.Fingerprint);
    }

    [Fact]
    public async Task TransientThenSuccess_RetriesInProcess()
    {
        using var db = new TempDatabase();
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            return calls < 3 ? throw new TimeoutException() : Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { Classifier = FailureClassifier.CreateDefault(5) });

        var result = await wrapped(Envelope("m1"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Succeeded, result.Outcome);
        Assert.Equal(3, result.Attempts);
    }

    [Fact]
    public async Task TransientForever_BecomesPoisonAfterBudget()
    {
        using var db = new TempDatabase();
        var calls = 0;
        var clock = new ManualClock(Samples.T0);
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            clock.Now = clock.Now.AddSeconds(1);
            throw new TimeoutException("broker slow");
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = FailureClassifier.CreateDefault(4),
            TimeProvider = clock,
        });

        var result = await wrapped(Envelope("m1"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(FailureKind.Poison, result.Kind);
        Assert.Equal(4, calls);
        var stored = await db.Store.GetAsync("m1", "orders");
        Assert.Equal(4, stored!.Attempts);
        Assert.True(stored.LastSeen > stored.FirstSeen);
    }

    [Fact]
    public async Task RetryInProcessDisabled_ReturnsRetryForTransport()
    {
        using var db = new TempDatabase();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new TimeoutException();
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });

        var result = await wrapped(Envelope("m1"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Retry, result.Outcome);
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task CallerCancellation_PropagatesAndIsNotQuarantined()
    {
        using var db = new TempDatabase();
        using var cts = new CancellationTokenSource();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wrapped(Envelope("m1"), cts.Token));
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task ManyFailuresWithSameCause_CollapseIntoOneFingerprint()
    {
        using var db = new TempDatabase();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
            throw new FormatException($"Price '{env.MessageId}' at line {env.MessageId.Length * 7} is invalid");
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store));

        for (var i = 0; i < 200; i++)
        {
            await wrapped(Envelope($"msg-{i}"), CancellationToken.None);
        }

        var groups = await db.Store.GroupAsync(QuarantineFilter.All);
        var group = Assert.Single(groups);
        Assert.Equal(200, group.Count);
    }

    [Fact]
    public async Task Metrics_RecordQuarantinePerFingerprint()
    {
        using var db = new TempDatabase();
        using var metrics = new QuarantineMetrics();
        var quarantined = new List<(long Value, string? Fingerprint)>();
        long processed = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == QuarantineMetrics.MeterName)
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) =>
        {
            if (inst.Name == "quarantine.messages.quarantined")
            {
                string? fp = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "fingerprint")
                    {
                        fp = tag.Value as string;
                    }
                }

                lock (quarantined)
                {
                    quarantined.Add((value, fp));
                }
            }
            else if (inst.Name == "quarantine.messages.processed")
            {
                Interlocked.Add(ref processed, value);
            }
        });
        listener.Start();

        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
            env.MessageId == "ok" ? Task.CompletedTask : throw new FormatException("bad");
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { Metrics = metrics });
        var r1 = await wrapped(Envelope("bad1"), CancellationToken.None);
        await wrapped(Envelope("bad2"), CancellationToken.None);
        await wrapped(Envelope("ok"), CancellationToken.None);

        Assert.Equal(2, quarantined.Count(q => q.Fingerprint == r1.Fingerprint));
        Assert.Equal(3, Interlocked.Read(ref processed));
    }

    [Fact]
    public async Task ChannelAdapter_RoutesRetriesBackWithHigherAttempt()
    {
        using var db = new TempDatabase();
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var retries = Channel.CreateUnbounded<IMessageEnvelope>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) => env.MessageId switch
        {
            "slow" => throw new TimeoutException(),
            "bad" => throw new FormatException("bad"),
            _ => Task.CompletedTask,
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });
        await input.Writer.WriteAsync(Envelope("ok"));
        await input.Writer.WriteAsync(Envelope("slow"));
        await input.Writer.WriteAsync(Envelope("bad"));
        input.Writer.Complete();

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped, retries.Writer);

        Assert.Equal(new ConsumerStats(1, 1, 1), stats);
        Assert.True(retries.Reader.TryRead(out var retried));
        Assert.Equal(2, retried.DeliveryAttempt);
    }

    [Fact]
    public async Task InMemoryBroker_RedeliversUntilPoisonThenAcks()
    {
        using var db = new TempDatabase();
        var broker = new InMemoryBroker();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
            env.MessageId == "flaky" ? throw new TimeoutException() : Task.CompletedTask;
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            RetryInProcess = false,
            Classifier = FailureClassifier.CreateDefault(3),
        });
        broker.Publish("orders", Envelope("good"));
        broker.Publish("orders", Envelope("flaky"));

        var stats = await broker.DrainAsync("orders", wrapped);

        Assert.Equal(new ConsumerStats(1, 2, 1), stats);
        Assert.Equal(0, broker.Count("orders"));
        Assert.Equal(0, broker.InFlightCount);
        var stored = await db.Store.GetAsync("flaky", "orders");
        Assert.Equal(FailureKind.Poison, stored!.Kind);
        Assert.Equal(3, stored.Attempts);
    }

    [Fact]
    public async Task StoreFailure_ReturnsStoreFailedWithHandlerAndStoreExceptions()
    {
        using var db = new TempDatabase();
        var store = new FaultyUpsertStore(db.Store, _ => true);
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new FormatException("bad");
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(store));

        var result = await wrapped(Envelope("m1", "{not json"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.StoreFailed, result.Outcome);
        Assert.Equal(1, result.Attempts);
        Assert.IsType<FormatException>(result.Exception);
        Assert.IsType<IOException>(result.StoreException);
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task StoreFailure_RecordsStoreErrorMetric()
    {
        using var db = new TempDatabase();
        using var metrics = new QuarantineMetrics();
        var errorTypes = new List<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == QuarantineMetrics.MeterName)
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, _, tags, _) =>
        {
            if (inst.Name != "quarantine.store.errors")
            {
                return;
            }

            string? source = null, type = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "source")
                {
                    source = tag.Value as string;
                }
                else if (tag.Key == "exception_type")
                {
                    type = tag.Value as string;
                }
            }

            if (source == "metrics-store")
            {
                lock (errorTypes)
                {
                    errorTypes.Add(type);
                }
            }
        });
        listener.Start();

        var store = new FaultyUpsertStore(db.Store, _ => true);
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new FormatException("bad");
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(store) { Metrics = metrics });

        await wrapped(MessageEnvelope.FromText("m1", "metrics-store", "{}"), CancellationToken.None);

        Assert.Equal(new List<string?> { nameof(IOException) }, errorTypes);
    }

    [Fact]
    public async Task ChannelAdapter_StoreFailure_RequeuesAndKeepsReading()
    {
        using var db = new TempDatabase();
        var input = Channel.CreateUnbounded<IMessageEnvelope>();
        var retries = Channel.CreateUnbounded<IMessageEnvelope>();
        var store = new FaultyUpsertStore(db.Store, m => m.MessageId == "bad");
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
            env.MessageId == "bad" ? throw new FormatException("bad") : Task.CompletedTask;
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(store));
        await input.Writer.WriteAsync(Envelope("ok1"));
        await input.Writer.WriteAsync(Envelope("bad"));
        await input.Writer.WriteAsync(Envelope("ok2"));
        input.Writer.Complete();

        var stats = await ChannelQuarantineConsumer.RunAsync(input.Reader, wrapped, retries.Writer);

        Assert.Equal(new ConsumerStats(2, 0, 0, 1), stats);
        Assert.True(retries.Reader.TryRead(out var requeued));
        Assert.Equal("bad", requeued.MessageId);
        Assert.Equal(2, requeued.DeliveryAttempt);
        Assert.Null(await db.Store.GetAsync("bad", "orders"));
    }

    [Fact]
    public async Task InMemoryBroker_StoreFailure_KeepsMessageInQueueAndRedelivers()
    {
        using var db = new TempDatabase();
        var broker = new InMemoryBroker();
        var upserts = 0;
        var store = new FaultyUpsertStore(db.Store, m => m.MessageId == "bad" && upserts++ == 0);
        var seen = new List<string>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) =>
        {
            seen.Add($"{env.MessageId}#{env.DeliveryAttempt}");
            return env.MessageId == "bad" ? throw new FormatException("bad") : Task.CompletedTask;
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(store) { RetryInProcess = false });
        broker.Publish("orders", Envelope("bad"));
        broker.Publish("orders", Envelope("good"));

        var stats = await broker.DrainAsync("orders", wrapped);

        Assert.Equal(new ConsumerStats(1, 0, 1, 1), stats);
        Assert.Equal(RedeliveryOrder, seen);
        Assert.Equal(0, broker.Count("orders"));
        Assert.Equal(0, broker.InFlightCount);
        var stored = await db.Store.GetAsync("bad", "orders");
        Assert.Equal(2, stored!.Attempts);
    }

    private static MessageEnvelope EnvelopeAt(string id, int deliveryAttempt) =>
        MessageEnvelope.FromText(id, "orders", "{}", new Dictionary<string, string>(), deliveryAttempt);

    [Fact]
    public async Task BudgetOfOne_FirstTransientFailureIsQuarantinedAsPoison()
    {
        using var db = new TempDatabase();
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            throw new TimeoutException();
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { Classifier = FailureClassifier.CreateDefault(1) });

        var result = await wrapped(Envelope("m1"), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(FailureKind.Poison, result.Kind);
        Assert.Equal(1, calls);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(1, (await db.Store.GetAsync("m1", "orders"))!.Attempts);
    }

    [Fact]
    public async Task IncomingAttemptAboveBudget_TransientFailureQuarantinesOnceAsPoisonWithIncomingAttempts()
    {
        using var db = new TempDatabase();
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            throw new TimeoutException();
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { Classifier = FailureClassifier.CreateDefault(3) });

        var result = await wrapped(EnvelopeAt("m1", 7), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(FailureKind.Poison, result.Kind);
        Assert.Equal(1, calls);
        Assert.Equal(7, result.Attempts);
        Assert.Equal(7, (await db.Store.GetAsync("m1", "orders"))!.Attempts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100)]
    public async Task NonPositiveDeliveryAttempt_IsTreatedAsFirstAttempt(int deliveryAttempt)
    {
        using var db = new TempDatabase();
        var delays = new List<int>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new TimeoutException();
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = FailureClassifier.CreateDefault(3),
            RetryDelay = n =>
            {
                delays.Add(n);
                return TimeSpan.Zero;
            },
        });

        var result = await wrapped(EnvelopeAt("m1", deliveryAttempt), CancellationToken.None);

        Assert.Equal(FailureKind.Poison, result.Kind);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(new List<int> { 1, 2 }, delays);
    }

    [Fact]
    public async Task RetryDelay_ReceivesOneBasedAttemptNumberOfTheFailedAttempt()
    {
        using var db = new TempDatabase();
        var delays = new List<int>();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) => throw new TimeoutException();
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = FailureClassifier.CreateDefault(5),
            RetryDelay = n =>
            {
                delays.Add(n);
                return TimeSpan.Zero;
            },
        });

        var result = await wrapped(EnvelopeAt("m1", 2), CancellationToken.None);

        Assert.Equal(5, result.Attempts);
        Assert.Equal(new List<int> { 2, 3, 4 }, delays);
    }

    [Fact]
    public async Task DefaultKindPermanentWithNoRules_QuarantinesAsPermanentOnFirstFailure()
    {
        using var db = new TempDatabase();
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            throw new TimeoutException();
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
        {
            Classifier = new FailureClassifier(3) { DefaultKind = FailureKind.Permanent },
        });

        var result = await wrapped(EnvelopeAt("m1", 2), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Quarantined, result.Outcome);
        Assert.Equal(FailureKind.Permanent, result.Kind);
        Assert.Equal(1, calls);
        Assert.Equal(2, result.Attempts);
    }

    [Fact]
    public async Task Attempts_EqualStartPlusInvocationsMinusOne_ForAllBudgetsStartsAndFailureCounts()
    {
        using var db = new TempDatabase();
        var id = 0;
        for (var max = 1; max <= 5; max++)
        {
            for (var start = -1; start <= 8; start++)
            {
                for (var failures = 0; failures <= 7; failures++)
                {
                    var calls = 0;
                    var delays = new List<int>();
                    Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
                    {
                        calls++;
                        return calls <= failures ? throw new TimeoutException() : Task.CompletedTask;
                    };
                    var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store)
                    {
                        Classifier = FailureClassifier.CreateDefault(max),
                        RetryDelay = n =>
                        {
                            delays.Add(n);
                            return TimeSpan.Zero;
                        },
                    });

                    var first = Math.Max(1, start);
                    var result = await wrapped(EnvelopeAt($"m{id++}", start), CancellationToken.None);

                    // Model: attempt numbers start at `first`; a transient failure at attempt >= max is poison.
                    var expectedCalls = 0;
                    var expectedOutcome = ConsumeOutcome.Succeeded;
                    for (var attempt = first; ; attempt++)
                    {
                        expectedCalls++;
                        if (expectedCalls > failures)
                        {
                            break;
                        }

                        if (attempt >= max)
                        {
                            expectedOutcome = ConsumeOutcome.Quarantined;
                            break;
                        }
                    }

                    var context = $"max={max} start={start} failures={failures}";
                    Assert.True(expectedOutcome == result.Outcome, context);
                    Assert.True(expectedCalls == calls, context);
                    Assert.True(first + calls - 1 == result.Attempts, context);
                    Assert.Equal(Enumerable.Range(first, Math.Max(0, calls - 1)), delays);
                    if (expectedOutcome == ConsumeOutcome.Quarantined)
                    {
                        Assert.Equal(FailureKind.Poison, result.Kind);
                        Assert.Equal(result.Attempts, (await db.Store.GetAsync($"m{id - 1}", "orders"))!.Attempts);
                    }
                }
            }
        }
    }

    [Fact]
    public async Task RetryInProcessDisabled_ReportsIncomingAttemptWithoutInvokingHandlerTwice()
    {
        using var db = new TempDatabase();
        var calls = 0;
        Func<IMessageEnvelope, CancellationToken, Task> handler = (_, _) =>
        {
            calls++;
            throw new TimeoutException();
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { RetryInProcess = false });

        var result = await wrapped(EnvelopeAt("m1", 4), CancellationToken.None);

        Assert.Equal(ConsumeOutcome.Retry, result.Outcome);
        Assert.Equal(1, calls);
        Assert.Equal(4, result.Attempts);
    }
}
