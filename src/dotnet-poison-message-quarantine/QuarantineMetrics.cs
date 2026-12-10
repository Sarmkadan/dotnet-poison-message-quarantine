using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PoisonMessageQuarantine;

/// <summary>
/// OpenTelemetry-compatible metrics. Subscribe to the meter named <see cref="MeterName"/>.
/// The quarantine rate per fingerprint is <c>quarantine.messages.quarantined</c> (tagged by fingerprint)
/// divided by <c>quarantine.messages.processed</c> for the same source.
/// </summary>
public sealed class QuarantineMetrics : IDisposable
{
    /// <summary>The meter name to enable in an OpenTelemetry MeterProvider.</summary>
    public const string MeterName = "PoisonMessageQuarantine";

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _processed;
    private readonly Counter<long> _quarantined;
    private readonly Counter<long> _replayed;
    private readonly Counter<long> _storeErrors;

    /// <summary>Creates metrics using an <see cref="IMeterFactory"/> when available.</summary>
    public QuarantineMetrics(IMeterFactory? meterFactory = null)
    {
        if (meterFactory is null)
        {
            _meter = new Meter(MeterName, "0.1.0");
            _ownsMeter = true;
        }
        else
        {
            _meter = meterFactory.Create(MeterName, "0.1.0");
        }

        _processed = _meter.CreateCounter<long>("quarantine.messages.processed", "{message}", "Messages handled, tagged by source and outcome.");
        _quarantined = _meter.CreateCounter<long>("quarantine.messages.quarantined", "{message}", "Messages moved to quarantine, tagged by fingerprint, source and kind.");
        _replayed = _meter.CreateCounter<long>("quarantine.messages.replayed", "{message}", "Messages replayed out of quarantine, tagged by fingerprint and result.");
        _storeErrors = _meter.CreateCounter<long>("quarantine.store.errors", "{error}", "Quarantine store writes that failed, tagged by source and exception type.");
    }

    internal void RecordProcessed(string source, ConsumeOutcome outcome)
    {
        _processed.Add(1, new TagList { { "source", source }, { "outcome", outcome.ToString().ToLowerInvariant() } });
    }

    internal void RecordQuarantined(string source, string fingerprint, FailureKind kind)
    {
        _quarantined.Add(1, new TagList { { "source", source }, { "fingerprint", fingerprint }, { "kind", kind.ToString().ToLowerInvariant() } });
    }

    internal void RecordStoreError(string source, Exception exception)
    {
        _storeErrors.Add(1, new TagList { { "source", source }, { "exception_type", exception.GetType().Name } });
    }

    internal void RecordReplayed(string fingerprint, bool success)
    {
        _replayed.Add(1, new TagList { { "fingerprint", fingerprint }, { "result", success ? "success" : "failure" } });
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }
}
