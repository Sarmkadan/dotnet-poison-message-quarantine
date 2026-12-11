using System.Collections.Concurrent;
using System.Text.Json;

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
    public async Task Replay_IntoDecoratedHandlerThatFailsAgain_KeepsMessage()
    {
        using var db = new TempDatabase();
        var clock = new ManualClock(Samples.T0);
        var consume = ((Func<IMessageEnvelope, CancellationToken, Task>)((_, _) => throw new FormatException("bad")))
            .ConsumeWithQuarantine(new QuarantineOptions(db.Store) { TimeProvider = clock });
        await consume(MessageEnvelope.FromText("m1", "orders", "{}"), CancellationToken.None);
        clock.Now = clock.Now.AddMinutes(1);

        var report = await new QuarantineReplayer(db.Store).ReplayAsync(
            new ReplayPolicy(),
            async (env, ct) => await consume(env, ct));

        Assert.Equal(0, report.Replayed);
        Assert.Equal(1, report.Failed);
        var kept = await db.Store.GetAsync("m1", "orders");
        Assert.NotNull(kept);
        Assert.Equal(1, kept.ReplayCount);
    }

    [Fact]
    public async Task Replay_IntoDecoratedHandlerThatNowSucceeds_RemovesMessage()
    {
        using var db = new TempDatabase();
        var clock = new ManualClock(Samples.T0);
        var failing = true;
        var consume = ((Func<IMessageEnvelope, CancellationToken, Task>)((_, _) =>
            failing ? throw new FormatException("bad") : Task.CompletedTask))
            .ConsumeWithQuarantine(new QuarantineOptions(db.Store) { TimeProvider = clock });
        await consume(MessageEnvelope.FromText("m1", "orders", "{}"), CancellationToken.None);
        clock.Now = clock.Now.AddMinutes(1);
        failing = false;

        var report = await new QuarantineReplayer(db.Store).ReplayAsync(
            new ReplayPolicy(),
            async (env, ct) => await consume(env, ct));

        Assert.Equal(1, report.Replayed);
        Assert.Equal(0, report.Failed);
        Assert.Null(await db.Store.GetAsync("m1", "orders"));
    }

    [Fact]
    public async Task Replay_CancelledDuringDelivery_StillRemovesDeliveredMessage()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        await db.Store.UpsertAsync(Samples.Message("m2", lastSeen: Samples.T0.AddMinutes(1)));
        using var cancellation = new CancellationTokenSource();
        var calls = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(() => new QuarantineReplayer(db.Store).ReplayAsync(
            new ReplayPolicy(),
            (_, _) =>
            {
                calls++;
                cancellation.Cancel();
                return Task.CompletedTask;
            },
            cancellation.Token));

        Assert.Equal(1, calls);
        Assert.Null(await db.Store.GetAsync("m1", "orders"));
        Assert.Equal(0, (await db.Store.GetAsync("m2", "orders"))!.ReplayCount);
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

    [Fact]
    public void SchemaDiff_UnionTypeArray_AcceptsEveryListedType()
    {
        const string unionSchema = """{"type":"object","properties":{"note":{"type":["string","null"]}}}""";

        Assert.Empty(PayloadSchemaDiff.Compare("""{"note":null}""", unionSchema));
        Assert.Empty(PayloadSchemaDiff.Compare("""{"note":"text"}""", unionSchema));

        var d = Assert.Single(PayloadSchemaDiff.Compare("""{"note":5}""", unionSchema));
        Assert.Equal("$.note", d.Path);
        Assert.Equal(SchemaDifferenceKind.TypeMismatch, d.Kind);
        Assert.Contains("[string,null]", d.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaDiff_IntegerVersusNumber_TreatsZeroFractionAndExponentAsInteger()
    {
        const string numericSchema = """{"type":"object","properties":{"i":{"type":"integer"},"n":{"type":"number"}}}""";

        Assert.Empty(PayloadSchemaDiff.Compare("""{"i":1.0,"n":1.0}""", numericSchema));
        Assert.Empty(PayloadSchemaDiff.Compare("""{"i":1e3,"n":1e3}""", numericSchema));

        var diffs = PayloadSchemaDiff.Compare("""{"i":1.5,"n":1e3}""", numericSchema);
        var d = Assert.Single(diffs);
        Assert.Equal("$.i", d.Path);
        Assert.Equal(SchemaDifferenceKind.TypeMismatch, d.Kind);
    }

    [Fact]
    public void SchemaDiff_DeeplyNestedArrays_ReportsMismatchAtInnermostIndex()
    {
        const string nestedSchema = """{"type":"array","items":{"type":"array","items":{"type":"array","items":{"type":"integer"}}}}""";

        Assert.Empty(PayloadSchemaDiff.Compare("[[[1],[2,3]],[[4]]]", nestedSchema));

        var d = Assert.Single(PayloadSchemaDiff.Compare("""[[[1],[2,3]],[[4,"x"]]]""", nestedSchema));
        Assert.Equal("$[1][0][1]", d.Path);
        Assert.Equal(SchemaDifferenceKind.TypeMismatch, d.Kind);
    }

    [Fact]
    public void SchemaDiff_RootArrayAgainstObjectSchema_ReportsTypeMismatchAtRoot()
    {
        var d = Assert.Single(PayloadSchemaDiff.Compare("[1,2]", Schema));

        Assert.Equal("$", d.Path);
        Assert.Equal(SchemaDifferenceKind.TypeMismatch, d.Kind);
        Assert.Contains("got array", d.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaDiff_EmptyObject_ReportsEveryRequiredPropertyMissing()
    {
        var diffs = PayloadSchemaDiff.Compare("{}", Schema);

        Assert.All(diffs, d => Assert.Equal(SchemaDifferenceKind.MissingRequired, d.Kind));
        Assert.Equal(["$.id", "$.amount", "$.currency"], diffs.Select(d => d.Path));
    }

    [Fact]
    public void SchemaDiff_UnicodePropertyNames_MatchByDecodedNameAndReportUnexpected()
    {
        const string unicodeSchema = """{"type":"object","required":["名前"],"additionalProperties":false,"properties":{"名前":{"type":"string"}}}""";

        // The escaped form of the required name decodes to the same property.
        Assert.Empty(PayloadSchemaDiff.Compare("""{"名前":"太郎"}""", unicodeSchema));

        var d = Assert.Single(PayloadSchemaDiff.Compare("""{"名前":"太郎","naïve":1}""", unicodeSchema));
        Assert.Equal("$.naïve", d.Path);
        Assert.Equal(SchemaDifferenceKind.UnexpectedProperty, d.Kind);
    }

    [Fact]
    public void SchemaDiff_Utf8BomPayload_IsComparedWithoutTheBom()
    {
        const string json = """{"id":"1","amount":9.5,"currency":"EUR"}""";
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(json)).ToArray();
        var message = Samples.Message("m1") with { Payload = bytes };

        Assert.Equal(json, message.PayloadText);
        Assert.Empty(PayloadSchemaDiff.Compare(message.PayloadText, Schema));
    }

    [Fact]
    public void SchemaDiff_EnumWithObjectValues_MatchesStructurallyRegardlessOfKeyOrder()
    {
        const string enumSchema = """{"enum":[{"a":1,"b":[1,2]},{"c":null}]}""";

        Assert.DoesNotContain(PayloadSchemaDiff.Compare("""{"b":[1,2],"a":1}""", enumSchema), d => d.Kind == SchemaDifferenceKind.EnumMismatch);
        Assert.DoesNotContain(PayloadSchemaDiff.Compare("""{"c":null}""", enumSchema), d => d.Kind == SchemaDifferenceKind.EnumMismatch);

        var mismatch = PayloadSchemaDiff.Compare("""{"a":1,"b":[1,3]}""", enumSchema);
        var d = Assert.Single(mismatch, x => x.Kind == SchemaDifferenceKind.EnumMismatch);
        Assert.Equal("$", d.Path);
    }

    [Fact]
    public void SchemaDiff_InvalidSchemaJson_ThrowsJsonException()
    {
        Assert.ThrowsAny<JsonException>(() => PayloadSchemaDiff.Compare("{}", "{oops"));
    }
}
