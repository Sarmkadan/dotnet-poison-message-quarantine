namespace PoisonMessageQuarantine.Tests;

/// <summary>
/// Several <see cref="SqliteQuarantineStore"/> instances on one file, as in production where the consumer and the CLI
/// are separate processes. Each instance has its own initialisation state and its own connections.
/// </summary>
public class SqliteMultiInstanceTests
{
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task FreshInstances_FirstUpsertsRacing_AllSucceed()
    {
        using var db = new TempDatabase();
        using var cts = new CancellationTokenSource(OverallTimeout);
        var stores = Enumerable.Range(0, 4).Select(_ => new SqliteQuarantineStore(db.Path)).ToArray();

        await Task.WhenAll(stores.Select((store, i) =>
            store.UpsertAsync(Samples.Message($"r{i}"), cts.Token)));

        Assert.Equal(4, (await db.Store.ListAsync(QuarantineFilter.All, cts.Token)).Count);
    }

    [Fact]
    public async Task Reader_DuringWriterUpserts_NeverFailsAndNeverOvercounts()
    {
        using var db = new TempDatabase();
        using var cts = new CancellationTokenSource(OverallTimeout);
        var writer = new SqliteQuarantineStore(db.Path);
        var reader = new SqliteQuarantineStore(db.Path);
        var writerDone = false;

        var writeTask = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 200; i++)
                {
                    await writer.UpsertAsync(Samples.Message($"w{i}", $"fp{i % 5}"), cts.Token);
                }
            }
            finally
            {
                Volatile.Write(ref writerDone, true);
            }
        });

        var maxGroupCount = 0;
        var readTask = Task.Run(async () =>
        {
            while (!Volatile.Read(ref writerDone))
            {
                await reader.ListAsync(QuarantineFilter.All, cts.Token);
                foreach (var group in await reader.GroupAsync(QuarantineFilter.All, cts.Token))
                {
                    maxGroupCount = Math.Max(maxGroupCount, group.Count);
                }
            }
        });

        await Task.WhenAll(writeTask, readTask);

        Assert.True(maxGroupCount <= 200, $"group count {maxGroupCount} exceeds 200");
        Assert.Equal(200, (await reader.ListAsync(QuarantineFilter.All, cts.Token)).Count);
    }

    [Fact]
    public async Task Purge_RacingWithUpserts_OnlyNewerRowsRemain()
    {
        using var db = new TempDatabase();
        using var cts = new CancellationTokenSource(OverallTimeout);
        var cutoff = Samples.T0.AddDays(-7);
        var writer = new SqliteQuarantineStore(db.Path);
        var purger = new SqliteQuarantineStore(db.Path);
        var writerDone = false;

        var writeTask = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 100; i++)
                {
                    var lastSeen = i % 2 == 0 ? Samples.T0.AddDays(-10) : Samples.T0;
                    await writer.UpsertAsync(Samples.Message($"p{i}", lastSeen: lastSeen), cts.Token);
                }
            }
            finally
            {
                Volatile.Write(ref writerDone, true);
            }
        });

        var purgeTask = Task.Run(async () =>
        {
            while (!Volatile.Read(ref writerDone))
            {
                await purger.PurgeAsync(cutoff, cts.Token);
            }
        });

        await Task.WhenAll(writeTask, purgeTask);
        // Purges that ran mid-write may have missed old rows that were inserted later; one final purge settles it.
        await purger.PurgeAsync(cutoff, cts.Token);

        var remaining = await db.Store.ListAsync(QuarantineFilter.All, cts.Token);
        Assert.Equal(50, remaining.Count);
        Assert.All(remaining, m => Assert.True(m.LastSeen >= cutoff));
    }

    [Fact]
    public async Task Remove_SameIdFromTwoInstances_ReturnsTrueExactlyOnce()
    {
        using var db = new TempDatabase();
        using var cts = new CancellationTokenSource(OverallTimeout);
        var a = new SqliteQuarantineStore(db.Path);
        var b = new SqliteQuarantineStore(db.Path);

        for (var round = 0; round < 20; round++)
        {
            var id = $"rm{round}";
            await a.UpsertAsync(Samples.Message(id), cts.Token);

            var results = await Task.WhenAll(a.RemoveAsync(id, "orders", cts.Token), b.RemoveAsync(id, "orders", cts.Token));

            Assert.Equal(1, results.Count(r => r));
        }

        Assert.Empty(await db.Store.ListAsync(QuarantineFilter.All, cts.Token));
    }
}
