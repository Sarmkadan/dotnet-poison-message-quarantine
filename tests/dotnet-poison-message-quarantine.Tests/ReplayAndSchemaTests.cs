using System.Collections.Concurrent;

namespace PoisonMessageQuarantine.Tests;

public class ReplayAndSchemaTests
{
    [Fact]
    public async Task Replay_Success_RemovesAndForwardsWithHeaders()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", "fpA"));
        await db.Store.UpsertAsync(Samples.Message("m2", "fpB"));
        var received = new List<IMessageEnvelope>();

        var report = await new QuarantineReplayer(db.Store).ReplayAsync(
            new ReplayPolicy { Filter = new QuarantineFilter { Fingerprint = "fpA" } },
            (env, _) => { received.Add(env); return Task.CompletedTask; });

        Assert.Equal(1, report.Replayed);
        Assert.Equal("fpA", Assert.Single(received).Headers["x-quarantine-fingerprint"]);
        Assert.Null(await db.Store.GetAsync("m1", "orders"));
        Assert.NotNull(await db.Store.GetAsync("m2", "orders"));
    }

    [Fact]
    public async Task Replay_TargetFails_KeepsMessageAndIncrementsReplayCount()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));

        var report = await new QuarantineReplayer(db.Store).ReplayAsync(new ReplayPolicy(), (_, _) => throw new IOException("down"));

        Assert.Equal(1, report.Failed);
        Assert.Equal(1, (await db.Store.GetAsync("m1", "orders"))!.ReplayCount);
    }

    [Fact]
    public async Task Replay_RespectsMaxReplaysAndMaxMessages()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("exhausted") with { ReplayCount = 3 });
        for (var i = 0; i < 4; i++)
        {
            await db.Store.UpsertAsync(Samples.Message($"m{i}"));
        }

        var report = await new QuarantineReplayer(db.Store).ReplayAsync(
            new ReplayPolicy { MaxMessages = 2, MaxReplaysPerMessage = 3 },
            (_, _) => Task.CompletedTask);

        Assert.Equal(2, report.Replayed);
        Assert.Equal(3, report.Skipped);
        Assert.Equal(3, (await db.Store.ListAsync(QuarantineFilter.All)).Count);
    }

    [Fact]
    public async Task Replay_DryRun_ChangesNothing()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        var calls = 0;

        var report = await new QuarantineReplayer(db.Store).ReplayAsync(
            new ReplayPolicy { DryRun = true },
            (_, _) => { calls++; return Task.CompletedTask; });

        Assert.Equal(1, report.Replayed);
        Assert.Equal(0, calls);
        Assert.NotNull(await db.Store.GetAsync("m1", "orders"));
    }

    [Fact]
    public async Task Replay_ConcurrentRuns_DeliverEachMessageExactlyOnce()
    {
        using var db = new TempDatabase();
        const int messageCount = 200;
        for (var i = 0; i < messageCount; i++)
        {
            await db.Store.UpsertAsync(Samples.Message($"m{i}", $"fp{i % 5}"));
        }

        var deliveries = new ConcurrentBag<string>();
        Task<ReplayReport> RunReplay() => new QuarantineReplayer(db.Store).ReplayAsync(
            new ReplayPolicy(),
            async (env, ct) =>
            {
                deliveries.Add(env.MessageId);
                await Task.Delay(1, ct);
            });

        var reports = await Task.WhenAll(RunReplay(), RunReplay());

        var deliveryCounts = deliveries.GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(messageCount, deliveryCounts.Count);
        Assert.All(deliveryCounts, pair => Assert.Equal(1, pair.Value));
        Assert.Equal(messageCount, reports[0].Replayed + reports[1].Replayed);
        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All));
    }

    private const string Schema = """
        {
          "type": "object",
          "required": ["id", "amount", "currency"],
          "additionalProperties": false,
          "properties": {
            "id": { "type": "string" },
            "amount": { "type": "number" },
            "currency": { "enum": ["EUR", "USD"] },
            "lines": { "type": "array", "items": { "type": "object", "required": ["sku"], "properties": { "sku": { "type": "string" }, "qty": { "type": "integer" } } } }
          }
        }
        """;

    [Fact]
    public void SchemaDiff_ValidPayload_NoDifferences()
    {
        Assert.Empty(PayloadSchemaDiff.Compare("""{"id":"1","amount":9.5,"currency":"EUR","lines":[{"sku":"a","qty":2}]}""", Schema));
    }

    [Fact]
    public void SchemaDiff_ReportsTypeMissingEnumUnexpectedAndNested()
    {
        var diffs = PayloadSchemaDiff.Compare("""{"id":1,"currency":"GBP","extra":true,"lines":[{"qty":1.5}]}""", Schema);

        Assert.Contains(diffs, d => d is { Path: "$.id", Kind: SchemaDifferenceKind.TypeMismatch });
        Assert.Contains(diffs, d => d is { Path: "$.amount", Kind: SchemaDifferenceKind.MissingRequired });
        Assert.Contains(diffs, d => d is { Path: "$.currency", Kind: SchemaDifferenceKind.EnumMismatch });
        Assert.Contains(diffs, d => d is { Path: "$.extra", Kind: SchemaDifferenceKind.UnexpectedProperty });
        Assert.Contains(diffs, d => d is { Path: "$.lines[0].sku", Kind: SchemaDifferenceKind.MissingRequired });
        Assert.Contains(diffs, d => d is { Path: "$.lines[0].qty", Kind: SchemaDifferenceKind.TypeMismatch });
    }

    [Fact]
    public void SchemaDiff_InvalidJson_ReportsSingleDifference()
    {
        var d = Assert.Single(PayloadSchemaDiff.Compare("{oops", Schema));
        Assert.Equal(SchemaDifferenceKind.InvalidJson, d.Kind);
    }

    [Fact]
    public void SchemaDiff_ExtraPropertyAllowed_IsInformational()
    {
        var d = Assert.Single(PayloadSchemaDiff.Compare("""{"a":1,"b":2}""", """{"type":"object","properties":{"a":{"type":"integer"}}}"""));
        Assert.Equal(SchemaDifferenceKind.ExtraProperty, d.Kind);
        Assert.False(d.IsError);
    }
}
