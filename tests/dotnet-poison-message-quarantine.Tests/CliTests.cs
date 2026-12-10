using PoisonMessageQuarantine.Cli;

namespace PoisonMessageQuarantine.Tests;

public class CliTests
{
    private static async Task<(int Code, string Out, string Err)> Run(TempDatabase db, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new CliApp(stdout, stderr, new ManualClock(Samples.T0));
        var code = await app.RunAsync([.. args, "--db", db.Path]);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task List_GroupsByFingerprint()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1", "fpA"));
        await db.Store.UpsertAsync(Samples.Message("2", "fpA"));
        await db.Store.UpsertAsync(Samples.Message("3", "fpB"));

        var (code, output, _) = await Run(db, "list");

        Assert.Equal(0, code);
        Assert.Contains("3 message(s) in 2 fingerprint group(s)", output, StringComparison.Ordinal);
        Assert.True(output.IndexOf("fpA", StringComparison.Ordinal) < output.IndexOf("fpB", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Show_PrintsChainAndPrettyPayload()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", payload: """{"id":42}"""));

        var (code, output, _) = await Run(db, "show", "m1");

        Assert.Equal(0, code);
        Assert.Contains("System.FormatException: bad fp1", output, StringComparison.Ordinal);
        Assert.Contains("\"id\": 42", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_AmbiguousId_AsksForSource()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", source: "a"));
        await db.Store.UpsertAsync(Samples.Message("m1", source: "b"));

        var (code, _, err) = await Run(db, "show", "m1");

        Assert.Equal(2, code);
        Assert.Contains("--source", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_ReportsErrorsWithExitCodeOne()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", payload: """{"amount":"ten"}"""));
        var schema = Path.Combine(db.Directory, "schema.json");
        await File.WriteAllTextAsync(schema, """{"type":"object","required":["id"],"properties":{"amount":{"type":"number"}}}""");

        var (code, output, _) = await Run(db, "diff", "m1", "--schema", schema);

        Assert.Equal(1, code);
        Assert.Contains("$.id  MissingRequired", output, StringComparison.Ordinal);
        Assert.Contains("$.amount  TypeMismatch", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_WritesJsonLinesAndRemovesMessages()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1", "fpA"));
        await db.Store.UpsertAsync(Samples.Message("2", "fpB"));
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (code, output, _) = await Run(db, "replay", "--filter", "fingerprint=fpA", "--out", outFile);

        Assert.Equal(0, code);
        Assert.Contains("replayed=1 failed=0", output, StringComparison.Ordinal);
        var line = Assert.Single(await File.ReadAllLinesAsync(outFile));
        Assert.Contains("\"messageId\":\"1\"", line, StringComparison.Ordinal);
        Assert.Single(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task Purge_OlderThan_UsesClock()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("old", lastSeen: Samples.T0.AddDays(-8)));
        await db.Store.UpsertAsync(Samples.Message("recent", lastSeen: Samples.T0.AddDays(-1)));

        var (code, output, _) = await Run(db, "purge", "--older-than", "7d");

        Assert.Equal(0, code);
        Assert.Contains("purged 1 message(s)", output, StringComparison.Ordinal);
        Assert.NotNull(await db.Store.GetAsync("recent", "orders"));
    }

    [Theory]
    [InlineData("purge", "--older-than", "7x")]
    [InlineData("replay", "--filter", "colour=red", "--dry-run")]
    [InlineData("frobnicate")]
    public async Task InvalidInput_ReturnsExitCodeTwo(params string[] args)
    {
        using var db = new TempDatabase();
        var (code, _, err) = await Run(db, args);
        Assert.Equal(2, code);
        Assert.StartsWith("error:", err, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseDuration_SupportsUnits()
    {
        Assert.Equal(TimeSpan.FromDays(14), CommandLineArgs.ParseDuration("2w"));
        Assert.Equal(TimeSpan.FromMinutes(30), CommandLineArgs.ParseDuration("30m"));
    }
}
