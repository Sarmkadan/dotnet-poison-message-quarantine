# dotnet-poison-message-quarantine

Transport-agnostic poison-message detection, a quarantine store and a replay CLI for .NET queue consumers.

## What

- **`ConsumeWithQuarantine(handler)`** - a decorator for any `Func<IMessageEnvelope, CancellationToken, Task>` handler.
  Failures are classified as *transient*, *permanent* or *poison*; transient ones are retried (in-process or by the
  transport), the rest go to quarantine with payload, headers, full exception chain, attempts and first/last seen.
- **Fingerprinting** - exceptions are hashed by type chain, normalized message (numbers, GUIDs and quoted values
  removed) and top stack frame, so 10,000 failures collapse into a handful of root causes.
- **`IQuarantineStore`** with a SQLite implementation (`SqliteQuarantineStore`).
- **`QuarantineReplayer` + `ReplayPolicy`** - replay by filter, with per-message replay limits and dry runs.
- **`PayloadSchemaDiff`** - explains why a payload was rejected by comparing it with a JSON Schema subset.
- **OpenTelemetry metrics** on meter `PoisonMessageQuarantine`: `quarantine.messages.processed`,
  `quarantine.messages.quarantined` (tagged by `fingerprint`) and `quarantine.messages.replayed`.
- **Adapters**: `System.Threading.Channels` (`ChannelQuarantineConsumer`) and an in-memory fake broker (`InMemoryBroker`).
- **`quarantine` dotnet tool** - `list`, `show`, `diff`, `replay`, `purge`.

## Why

Every queue consumer ends up with its own hand-rolled dead-letter logic: a retry counter here, a catch-all there,
and a dead-letter queue nobody can read. This library separates the policy (what counts as poison, where it goes,
how it comes back) from the transport, and gives operators one tool to triage failures by root cause.

## Install

```bash
dotnet add package PoisonMessageQuarantine
dotnet tool install --local PoisonMessageQuarantine.Tool
```

Requires .NET 10.

## Quick start

```csharp
using PoisonMessageQuarantine;

var store = new SqliteQuarantineStore("quarantine.db");
using var metrics = new QuarantineMetrics();

Func<IMessageEnvelope, CancellationToken, Task> handler = async (msg, ct) =>
{
    var order = JsonSerializer.Deserialize<Order>(msg.Payload.Span)!; // JsonException -> permanent
    await orders.SaveAsync(order, ct);                                // TimeoutException -> transient
};

var consume = handler.ConsumeWithQuarantine(new QuarantineOptions(store)
{
    Classifier = FailureClassifier.CreateDefault(maxAttempts: 5)
        .On<DbUpdateException>(FailureKind.Permanent, e => e.Message.Contains("constraint")),
    RetryDelay = attempt => TimeSpan.FromMilliseconds(100 * attempt),
    Metrics = metrics,
});

// System.Threading.Channels
var stats = await ChannelQuarantineConsumer.RunAsync(channel.Reader, consume);
```

With `RetryInProcess = false` the decorator returns `ConsumeOutcome.Retry` for transient failures so the transport
redelivers; the transport-reported `DeliveryAttempt` is used against the attempt budget.

### CLI

```bash
export QUARANTINE_DB=./quarantine.db
quarantine list                                   # groups by fingerprint, largest first
quarantine list --messages --filter source=orders --limit 20
quarantine show order-123
quarantine diff order-123 --schema order.schema.json
quarantine replay --filter fingerprint=3fa2c1d09e8b7a65 --out replay.jsonl --max 100
quarantine purge --older-than 14d --dry-run
```

`replay` writes one JSON line per message (`messageId`, `source`, `headers`, `payloadBase64`) which a producer can
feed back to the broker. Filter keys: `fingerprint`, `source`, `type`, `kind`.

## Build and test

```bash
dotnet build
dotnet test
```

Tests run fully offline.

## Roadmap

- v0.2: RabbitMQ, Kafka and SQS adapters as separate packages; direct replay into a transport from the CLI
- Retention policies and size caps for the store; batch upserts
- Fingerprint tuning (custom normalizers, stack depth)
- Histograms for time-in-quarantine

Out of scope: web UI, automatic payload repair.

## License

MIT - see [LICENSE](LICENSE).
