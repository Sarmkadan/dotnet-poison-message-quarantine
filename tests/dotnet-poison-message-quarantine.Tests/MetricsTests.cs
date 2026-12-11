using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace PoisonMessageQuarantine.Tests;

public class MetricsTests
{
    private const string ProcessedCounter = "quarantine.messages.processed";
    private const string ReplayedCounter = "quarantine.messages.replayed";
    private static readonly string[] OutcomeTagKeys = ["outcome", "source"];
    private static readonly string[] ExpectedOutcomes = ["quarantined", "retry", "succeeded"];
    private static readonly string[] ExpectedReplayed = ["fp-replay-bad:failure:1", "fp-replay-ok:success:1"];

    [Fact]
    public async Task Processed_CountsEachOutcomeWithSourceAndOutcomeTags()
    {
        using var db = new TempDatabase();
        const string source = "metrics-processed-outcomes";
        using var recorder = new MeasurementRecorder();
        using var metrics = new QuarantineMetrics();
        Func<IMessageEnvelope, CancellationToken, Task> handler = (env, _) => env.MessageId switch
        {
            "ok" => Task.CompletedTask,
            "perm" => throw new FormatException("bad"),
            _ => throw new TimeoutException(),
        };
        var wrapped = handler.ConsumeWithQuarantine(new QuarantineOptions(db.Store) { Metrics = metrics, RetryInProcess = false });

        await wrapped(MessageEnvelope.FromText("ok", source, "{}"), CancellationToken.None);
        await wrapped(MessageEnvelope.FromText("perm", source, "{}"), CancellationToken.None);
        await wrapped(MessageEnvelope.FromText("flaky", source, "{}"), CancellationToken.None);

        var processed = recorder.For(ProcessedCounter).Where(m => (string?)m.Tags["source"] == source).ToList();
        Assert.Equal(3, processed.Count);
        Assert.All(processed, m => Assert.Equal(1L, m.Value));
        Assert.All(processed, m => Assert.Equal(OutcomeTagKeys, m.Tags.Keys.Order()));
        Assert.Equal(ExpectedOutcomes, processed.Select(m => (string?)m.Tags["outcome"]).Order());
    }

    [Fact]
    public async Task Replayed_ReportsSuccessAndFailureWithFingerprintTag()
    {
        using var db = new TempDatabase();
        using var recorder = new MeasurementRecorder();
        using var metrics = new QuarantineMetrics();
        await db.Store.UpsertAsync(Samples.Message("ok-1", "fp-replay-ok", "metrics-replay-results"));
        await db.Store.UpsertAsync(Samples.Message("bad-1", "fp-replay-bad", "metrics-replay-results"));

        var report = await new QuarantineReplayer(db.Store, metrics).ReplayAsync(
            new ReplayPolicy(),
            (env, _) => env.MessageId == "bad-1" ? throw new IOException("down") : Task.CompletedTask);

        Assert.Equal(1, report.Replayed);
        Assert.Equal(1, report.Failed);
        var replayed = recorder.For(ReplayedCounter)
            .Where(m => m.Tags["fingerprint"] is "fp-replay-ok" or "fp-replay-bad")
            .Select(m => $"{m.Tags["fingerprint"]}:{m.Tags["result"]}:{m.Value}")
            .Order()
            .ToList();
        Assert.Equal(ExpectedReplayed, replayed);
    }

    [Fact]
    public async Task Replayed_DryRunEmitsNoMeasurement()
    {
        using var db = new TempDatabase();
        using var recorder = new MeasurementRecorder();
        using var metrics = new QuarantineMetrics();
        await db.Store.UpsertAsync(Samples.Message("dry-1", "fp-replay-dry", "metrics-replay-dry"));

        var report = await new QuarantineReplayer(db.Store, metrics).ReplayAsync(
            new ReplayPolicy { DryRun = true },
            (_, _) => throw new InvalidOperationException("dry run must not deliver"));

        Assert.Equal(1, report.Replayed);
        Assert.DoesNotContain(recorder.For(ReplayedCounter), m => m.Tags["fingerprint"] as string == "fp-replay-dry");
    }

    [Fact]
    public async Task Dispose_WithFactoryMeter_LeavesFactoryMeterAndFactoryAlive()
    {
        using var db = new TempDatabase();
        using var recorder = new MeasurementRecorder();
        var factory = new TrackingMeterFactory();
        var metrics = new QuarantineMetrics(factory);
        var wrapped = ((Func<IMessageEnvelope, CancellationToken, Task>)((_, _) => Task.CompletedTask))
            .ConsumeWithQuarantine(new QuarantineOptions(db.Store) { Metrics = metrics });

        metrics.Dispose();
        await wrapped(MessageEnvelope.FromText("m1", "metrics-dispose-factory", "{}"), CancellationToken.None);

        Assert.False(factory.Disposed);
        var processed = recorder.For(ProcessedCounter).Where(m => (string?)m.Tags["source"] == "metrics-dispose-factory").ToList();
        Assert.Single(processed);
    }

    [Fact]
    public async Task Dispose_WithoutFactory_StopsMeasurements()
    {
        using var db = new TempDatabase();
        using var recorder = new MeasurementRecorder();
        var metrics = new QuarantineMetrics();
        var wrapped = ((Func<IMessageEnvelope, CancellationToken, Task>)((_, _) => Task.CompletedTask))
            .ConsumeWithQuarantine(new QuarantineOptions(db.Store) { Metrics = metrics });
        await wrapped(MessageEnvelope.FromText("before", "metrics-dispose-owned", "{}"), CancellationToken.None);

        metrics.Dispose();
        await wrapped(MessageEnvelope.FromText("after", "metrics-dispose-owned", "{}"), CancellationToken.None);

        var processed = recorder.For(ProcessedCounter).Where(m => (string?)m.Tags["source"] == "metrics-dispose-owned").ToList();
        Assert.Single(processed);
    }

    /// <summary>Listens to every instrument of the quarantine meter and keeps each measurement with its tags.</summary>
    private sealed class MeasurementRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();

        public MeasurementRecorder()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == QuarantineMetrics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var tagDictionary = new Dictionary<string, object?>();
                foreach (var tag in tags)
                {
                    tagDictionary[tag.Key] = tag.Value;
                }

                Measurements.Enqueue(new Measurement(instrument.Name, value, tagDictionary));
            });
            _listener.Start();
        }

        private ConcurrentQueue<Measurement> Measurements { get; } = new();

        public List<Measurement> For(string instrumentName) =>
            Measurements.Where(m => m.Instrument == instrumentName).ToList();

        public void Dispose() => _listener.Dispose();
    }

    private sealed record Measurement(string Instrument, long Value, Dictionary<string, object?> Tags);

    private sealed class TrackingMeterFactory : IMeterFactory
    {
        public bool Disposed { get; private set; }

        public Meter Create(MeterOptions options) => new(options);

        public void Dispose() => Disposed = true;
    }
}
