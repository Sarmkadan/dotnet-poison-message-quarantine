using Microsoft.Data.Sqlite;

namespace PoisonMessageQuarantine.Tests;

public class SqliteQuarantineStoreTests
{
    [Fact]
    public async Task Upsert_ThenGet_RoundTripsAllFields()
    {
        using var db = new TempDatabase();
        var msg = Samples.Message("m1", payload: "{\"a\":1}") with { Attempts = 4, Kind = FailureKind.Poison };
        await db.Store.UpsertAsync(msg);

        var loaded = await db.Store.GetAsync("m1", "orders");
        Assert.NotNull(loaded);
        Assert.Equal("{\"a\":1}", loaded.PayloadText);
        Assert.Equal("application/json", loaded.Headers["content-type"]);
        Assert.Equal(4, loaded.Attempts);
        Assert.Equal(FailureKind.Poison, loaded.Kind);
        Assert.Equal("System.FormatException", loaded.ExceptionChain[0].Type);
        Assert.Equal(Samples.T0, loaded.FirstSeen);
    }

    [Fact]
    public async Task Upsert_Existing_KeepsFirstSeenAndUpdatesLastSeen()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1") with { Attempts = 2 });
        var later = Samples.T0.AddHours(3);
        await db.Store.UpsertAsync(Samples.Message("m1", lastSeen: later) with { Attempts = 5 });

        var loaded = await db.Store.GetAsync("m1", "orders");
        Assert.Equal(Samples.T0, loaded!.FirstSeen);
        Assert.Equal(later, loaded.LastSeen);
        Assert.Equal(5, loaded.Attempts);
        Assert.Single(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task SameIdDifferentSource_AreSeparateRows()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", source: "a"));
        await db.Store.UpsertAsync(Samples.Message("m1", source: "b"));
        Assert.Equal(2, (await db.Store.ListAsync(QuarantineFilter.All)).Count);
    }

    [Fact]
    public async Task Group_CollapsesManyFailuresIntoFingerprints()
    {
        using var db = new TempDatabase();
        for (var i = 0; i < 30; i++)
        {
            await db.Store.UpsertAsync(Samples.Message($"a{i}", "fpA"));
        }

        for (var i = 0; i < 5; i++)
        {
            await db.Store.UpsertAsync(Samples.Message($"b{i}", "fpB"));
        }

        var groups = await db.Store.GroupAsync(QuarantineFilter.All);
        Assert.Equal(2, groups.Count);
        Assert.Equal(("fpA", 30), (groups[0].Fingerprint, groups[0].Count));
        Assert.Equal(("fpB", 5), (groups[1].Fingerprint, groups[1].Count));
        Assert.Equal("bad fpA", groups[0].SampleMessage);
    }

    [Fact]
    public async Task List_FiltersBySourceTypeAndFingerprint()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1", "fpA", "orders"));
        await db.Store.UpsertAsync(Samples.Message("2", "fpB", "orders"));
        await db.Store.UpsertAsync(Samples.Message("3", "fpA", "billing"));

        Assert.Single(await db.Store.ListAsync(new QuarantineFilter { Fingerprint = "fpA", Source = "orders" }));
        Assert.Equal(3, (await db.Store.ListAsync(new QuarantineFilter { ExceptionType = "Format" })).Count);
        Assert.Empty(await db.Store.ListAsync(new QuarantineFilter { ExceptionType = "Timeout" }));
        Assert.Equal(2, (await db.Store.ListAsync(new QuarantineFilter { Limit = 2 })).Count);
    }

    [Fact]
    public async Task Purge_RemovesOnlyOlderMessages()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("old", lastSeen: Samples.T0.AddDays(-10)));
        await db.Store.UpsertAsync(Samples.Message("new", lastSeen: Samples.T0));

        var deleted = await db.Store.PurgeAsync(Samples.T0.AddDays(-7));

        Assert.Equal(1, deleted);
        Assert.Null(await db.Store.GetAsync("old", "orders"));
        Assert.NotNull(await db.Store.GetAsync("new", "orders"));
    }

    [Fact]
    public async Task Store_PersistsAcrossInstances()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        var reopened = new SqliteQuarantineStore(db.Path);
        Assert.NotNull(await reopened.GetAsync("m1", "orders"));
    }

    [Fact]
    public async Task Upsert_ConcurrentWriters_AllRowsPersist()
    {
        using var db = new TempDatabase();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => db.Store.UpsertAsync(Samples.Message($"c{i}"))));
        Assert.Equal(40, (await db.Store.ListAsync(QuarantineFilter.All)).Count);
    }

    [Fact]
    public async Task TryClaimForReplay_IsExclusiveUntilReleasedOrExpired()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        var leaseUntil = DateTimeOffset.UtcNow.AddMinutes(5);

        Assert.True(await db.Store.TryClaimForReplayAsync("m1", "orders", leaseUntil));
        Assert.False(await db.Store.TryClaimForReplayAsync("m1", "orders", leaseUntil.AddMinutes(5)));

        await db.Store.ReleaseReplayClaimAsync("m1", "orders", leaseUntil);
        Assert.True(await db.Store.TryClaimForReplayAsync("m1", "orders", DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.True(await db.Store.TryClaimForReplayAsync("m1", "orders", leaseUntil));
        Assert.False(await db.Store.TryClaimForReplayAsync("missing", "orders", leaseUntil));
    }

    [Fact]
    public async Task Open_DatabaseWithoutLeaseColumn_AddsColumnAndAllowsClaims()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        using (var raw = new SqliteConnection($"Data Source={db.Path}"))
        {
            raw.Open();
            using var drop = raw.CreateCommand();
            drop.CommandText = "ALTER TABLE quarantined_messages DROP COLUMN replay_lease_until";
            drop.ExecuteNonQuery();
        }

        var reopened = new SqliteQuarantineStore(db.Path);

        Assert.True(await reopened.TryClaimForReplayAsync("m1", "orders", DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    [Fact]
    public async Task Constructor_PathContainingEqualsSign_IsTreatedAsFile()
    {
        using var temp = new TempDatabase();
        var dir = System.IO.Path.Combine(temp.Directory, "env=prod");
        System.IO.Directory.CreateDirectory(dir);
        var path = System.IO.Path.Combine(dir, "quarantine.db");
        var store = new SqliteQuarantineStore(path);

        await store.UpsertAsync(Samples.Message("m1"));

        Assert.NotNull(await store.GetAsync("m1", "orders"));
        Assert.True(System.IO.File.Exists(path));
    }

    [Fact]
    public async Task Constructor_FileNameContainingEqualsSign_IsTreatedAsFile()
    {
        using var temp = new TempDatabase();
        var path = System.IO.Path.Combine(temp.Directory, "a=b.db");
        var store = new SqliteQuarantineStore(path);

        await store.UpsertAsync(Samples.Message("m1"));

        Assert.NotNull(await store.GetAsync("m1", "orders"));
        Assert.True(System.IO.File.Exists(path));
    }

    [Fact]
    public async Task Constructor_ConnectionString_StillAccepted()
    {
        using var db = new TempDatabase();
        var store = new SqliteQuarantineStore($"Data Source={db.Path};Pooling=False");

        await store.UpsertAsync(Samples.Message("m1"));

        Assert.NotNull(await db.Store.GetAsync("m1", "orders"));
    }

    [Fact]
    public void Constructor_Whitespace_Throws()
    {
        Assert.Throws<ArgumentException>(() => new SqliteQuarantineStore("  "));
    }

    [Fact]
    public async Task NewDatabase_IsCreatedOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));

        Assert.Equal(OwnerOnly, System.IO.File.GetUnixFileMode(db.Path));
        var wal = db.Path + "-wal";
        if (System.IO.File.Exists(wal))
        {
            Assert.Equal(OwnerOnly, System.IO.File.GetUnixFileMode(wal));
        }
    }

    [Fact]
    public async Task ExistingDatabase_KeepsItsMode()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDatabase();
        var path = System.IO.Path.Combine(temp.Directory, "shared.db");
        System.IO.File.WriteAllBytes(path, []);
        System.IO.File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var store = new SqliteQuarantineStore(path);

        await store.UpsertAsync(Samples.Message("m1"));

        Assert.Equal(OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead, System.IO.File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task ConcurrentFirstOpen_OnNewPath_DoesNotThrow()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDatabase();
        var path = System.IO.Path.Combine(temp.Directory, "race.db");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            new SqliteQuarantineStore(path).UpsertAsync(Samples.Message($"c{i}"))));

        Assert.Equal(OwnerOnly, System.IO.File.GetUnixFileMode(path));
    }

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
}
