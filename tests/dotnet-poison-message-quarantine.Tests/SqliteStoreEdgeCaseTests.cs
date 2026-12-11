using System.Text;

namespace PoisonMessageQuarantine.Tests;

public class SqliteStoreEdgeCaseTests
{
    public static TheoryData<string> HostileIds() => new()
    {
        "'; DROP TABLE quarantined_messages;--",
        "a\"b",
        "%_%",
        "\u0001",
        new string('q', 4000),
        "заказ-№1",
        "🚚",
    };

    [Fact]
    public async Task Payload_AllByteValues_RoundTrip()
    {
        using var db = new TempDatabase();
        var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        Assert.Throws<DecoderFallbackException>(() => new UTF8Encoding(false, true).GetString(bytes));

        await db.Store.UpsertAsync(Samples.Message("bin") with { Payload = bytes });

        var loaded = await db.Store.GetAsync("bin", "orders");
        Assert.NotNull(loaded);
        Assert.Equal(bytes, loaded.Payload);
    }

    [Fact]
    public async Task Payload_Empty_RoundTripsAsEmptyArray()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("empty") with { Payload = [] });

        var loaded = await db.Store.GetAsync("empty", "orders");
        Assert.NotNull(loaded);
        Assert.NotNull(loaded.Payload);
        Assert.Empty(loaded.Payload);
    }

    [Fact]
    public async Task Payload_FiveMegabytes_RoundTrips()
    {
        using var db = new TempDatabase();
        var bytes = new byte[5 * 1024 * 1024];
        new Random(7).NextBytes(bytes);

        await db.Store.UpsertAsync(Samples.Message("big") with { Payload = bytes });

        var loaded = await db.Store.GetAsync("big", "orders");
        Assert.NotNull(loaded);
        Assert.True(bytes.AsSpan().SequenceEqual(loaded.Payload));
    }

    [Theory]
    [MemberData(nameof(HostileIds))]
    public async Task HostileIdentifiers_AreStoredLiterally(string value)
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message(value, source: value));
        await db.Store.UpsertAsync(Samples.Message("benign", source: "orders"));

        var loaded = await db.Store.GetAsync(value, value);
        Assert.NotNull(loaded);
        Assert.Equal(value, loaded.MessageId);
        Assert.Equal(value, loaded.Source);

        var bySource = await db.Store.ListAsync(new QuarantineFilter { Source = value });
        Assert.Equal(value, Assert.Single(bySource).MessageId);

        Assert.NotNull(await db.Store.GetAsync("benign", "orders"));
    }

    [Fact]
    public async Task Filter_HostileValues_AreParameters()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", "fp1", "orders"));
        await db.Store.UpsertAsync(Samples.Message("m2", "fp1", "orders"));
        await db.Store.UpsertAsync(Samples.Message("m3", "fp1", "orders"));
        const string hostile = "' OR '1'='1";

        Assert.Empty(await db.Store.ListAsync(new QuarantineFilter { Fingerprint = hostile }));
        Assert.Empty(await db.Store.ListAsync(new QuarantineFilter { Source = hostile }));
        Assert.Empty(await db.Store.ListAsync(new QuarantineFilter { ExceptionType = hostile }));
        Assert.Equal(3, (await db.Store.ListAsync(QuarantineFilter.All)).Count);
    }

    [Fact]
    public async Task Filter_ExceptionType_IsCaseSensitiveSubstring()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));

        Assert.Single(await db.Store.ListAsync(new QuarantineFilter { ExceptionType = "Format" }));
        Assert.Empty(await db.Store.ListAsync(new QuarantineFilter { ExceptionType = "format" }));
        Assert.Empty(await db.Store.ListAsync(new QuarantineFilter { ExceptionType = "%" }));
    }

    [Fact]
    public async Task Headers_UnicodeEmptyAndSpecialCharacters_RoundTrip()
    {
        using var db = new TempDatabase();
        var special = new Dictionary<string, string>
        {
            ["quote\"key"] = "va\"lue",
            ["back\\slash"] = "C:\\temp\\x",
            ["new\nline"] = "line1\r\nline2",
            ["ключ"] = "значение ✓",
            ["empty"] = string.Empty,
        };
        await db.Store.UpsertAsync(Samples.Message("special") with { Headers = special });
        await db.Store.UpsertAsync(Samples.Message("none") with { Headers = new Dictionary<string, string>() });

        var loadedSpecial = await db.Store.GetAsync("special", "orders");
        Assert.NotNull(loadedSpecial);
        Assert.Equal(special.Count, loadedSpecial.Headers.Count);
        foreach (var (key, value) in special)
        {
            Assert.Equal(value, loadedSpecial.Headers[key]);
        }

        var loadedNone = await db.Store.GetAsync("none", "orders");
        Assert.NotNull(loadedNone);
        Assert.Empty(loadedNone.Headers);
    }

    [Fact]
    public async Task Timestamps_WithOffset_RoundTripAsSameInstant()
    {
        using var db = new TempDatabase();
        var seen = new DateTimeOffset(2026, 3, 4, 10, 20, 30, 123, TimeSpan.FromHours(5.5)).AddTicks(4000);
        var expected = DateTimeOffset.FromUnixTimeMilliseconds(seen.ToUnixTimeMilliseconds());

        await db.Store.UpsertAsync(Samples.Message("t1", lastSeen: seen) with { FirstSeen = seen });

        var loaded = await db.Store.GetAsync("t1", "orders");
        Assert.NotNull(loaded);
        Assert.Equal(expected, loaded.FirstSeen);
        Assert.Equal(expected, loaded.LastSeen);
        Assert.Equal(TimeSpan.Zero, loaded.FirstSeen.Offset);
        Assert.Equal(TimeSpan.Zero, loaded.LastSeen.Offset);
    }

    [Fact]
    public async Task List_OrderIsLastSeenDescThenMessageId_AndLimitApplies()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("c"));
        await db.Store.UpsertAsync(Samples.Message("a"));
        await db.Store.UpsertAsync(Samples.Message("d", lastSeen: Samples.T0.AddHours(1)));
        await db.Store.UpsertAsync(Samples.Message("b"));

        var all = await db.Store.ListAsync(QuarantineFilter.All);
        Assert.Equal(["d", "a", "b", "c"], all.Select(m => m.MessageId));

        var limited = await db.Store.ListAsync(new QuarantineFilter { Limit = 3 });
        Assert.Equal(["d", "a", "b"], limited.Select(m => m.MessageId));
    }

    [Fact]
    public async Task Group_TieOnCount_OrdersByFingerprint_AndLimitApplies()
    {
        using var db = new TempDatabase();
        foreach (var (fp, count) in new[] { ("fpB", 2), ("fpA", 2), ("fpC", 3) })
        {
            for (var i = 0; i < count; i++)
            {
                await db.Store.UpsertAsync(Samples.Message($"{fp}-{i}", fp));
            }
        }

        var groups = await db.Store.GroupAsync(QuarantineFilter.All);
        Assert.Equal(["fpC", "fpA", "fpB"], groups.Select(g => g.Fingerprint));

        var limited = await db.Store.GroupAsync(new QuarantineFilter { Limit = 2 });
        Assert.Equal(["fpC", "fpA"], limited.Select(g => g.Fingerprint));
    }

    [Fact]
    public async Task Remove_Missing_ReturnsFalse()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));

        Assert.False(await db.Store.RemoveAsync("missing", "orders"));
        Assert.False(await db.Store.RemoveAsync("m1", "billing"));
        Assert.NotNull(await db.Store.GetAsync("m1", "orders"));
    }

    [Fact]
    public async Task MarkReplayed_IncrementsOnlyThatRow()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", source: "orders"));
        await db.Store.UpsertAsync(Samples.Message("m1", source: "billing"));

        await db.Store.MarkReplayedAsync("m1", "orders");

        Assert.Equal(1, (await db.Store.GetAsync("m1", "orders"))!.ReplayCount);
        Assert.Equal(0, (await db.Store.GetAsync("m1", "billing"))!.ReplayCount);
    }

    [Fact]
    public async Task Purge_CutoffIsExclusive()
    {
        using var db = new TempDatabase();
        var cutoff = Samples.T0;
        await db.Store.UpsertAsync(Samples.Message("edge", lastSeen: cutoff));
        await db.Store.UpsertAsync(Samples.Message("older", lastSeen: cutoff.AddMilliseconds(-1)));

        var deleted = await db.Store.PurgeAsync(cutoff);

        Assert.Equal(1, deleted);
        Assert.NotNull(await db.Store.GetAsync("edge", "orders"));
        Assert.Null(await db.Store.GetAsync("older", "orders"));
    }

    [Fact]
    public async Task TwoStoreInstances_SameFile_SeeEachOthersWrites()
    {
        using var db = new TempDatabase();
        var first = new SqliteQuarantineStore(db.Path);
        var second = new SqliteQuarantineStore(db.Path);

        await Task.WhenAll(WriteAsync(first, "a"), WriteAsync(second, "b"));

        var third = new SqliteQuarantineStore(db.Path);
        Assert.Equal(100, (await third.ListAsync(QuarantineFilter.All)).Count);
    }

    [Fact]
    public async Task Cancellation_PreCancelledToken_Throws()
    {
        using var db = new TempDatabase();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.Store.UpsertAsync(Samples.Message("m1"), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.Store.ListAsync(QuarantineFilter.All, cts.Token));

        await db.Store.UpsertAsync(Samples.Message("m2"));
        Assert.Equal("m2", Assert.Single(await db.Store.ListAsync(QuarantineFilter.All)).MessageId);
    }

    private static async Task WriteAsync(SqliteQuarantineStore store, string prefix)
    {
        for (var i = 0; i < 50; i++)
        {
            await store.UpsertAsync(Samples.Message($"{prefix}{i}"));
        }
    }
}
