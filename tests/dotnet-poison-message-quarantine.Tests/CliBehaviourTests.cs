using System.Text;
using System.Text.Json;
using PoisonMessageQuarantine.Cli;

namespace PoisonMessageQuarantine.Tests;

/// <summary>Pins the operator-facing contract of the CLI: exit codes, output lines and option handling.</summary>
public class CliBehaviourTests
{
    private static async Task<(int Code, string Out, string Err)> Run(TempDatabase db, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new CliApp(stdout, stderr, new ManualClock(Samples.T0));
        var code = await app.RunAsync([.. args, "--db", db.Path]);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static async Task<(int Code, string Out, string Err)> RunRaw(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new CliApp(stdout, stderr, new ManualClock(Samples.T0));
        var code = await app.RunAsync(args);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task NoArguments_PrintsUsageAndReturnsOne()
    {
        var (code, output, _) = await RunRaw();

        Assert.Equal(1, code);
        Assert.Contains("usage: quarantine", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    [InlineData("help")]
    public async Task HelpAliases_ReturnZero(string alias)
    {
        var (code, output, _) = await RunRaw(alias);

        Assert.Equal(0, code);
        Assert.Contains("usage: quarantine", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DbOption_EqualsForm_IsAccepted()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1"));

        var (code, output, err) = await RunRaw("list", $"--db={db.Path}");

        Assert.Equal(0, code);
        Assert.Empty(err);
        Assert.Contains("1 message(s) in 1 fingerprint group(s)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_Messages_FilterAndLimit()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("o1", "fpO", "orders", lastSeen: Samples.T0.AddHours(-3)));
        await db.Store.UpsertAsync(Samples.Message("o2", "fpO", "orders", lastSeen: Samples.T0.AddHours(-2)));
        await db.Store.UpsertAsync(Samples.Message("o3", "fpO", "orders", lastSeen: Samples.T0.AddHours(-1)));
        await db.Store.UpsertAsync(Samples.Message("b1", "fpB", "billing"));

        var (code, output, _) = await Run(db, "list", "--messages", "--filter", "source=orders", "--limit", "2");

        Assert.Equal(0, code);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("2 message(s)", lines[2]);
        foreach (var line in lines[..2])
        {
            Assert.Matches(@"^o[123]\torders\tfpO\tPermanent\tattempts=1\tlast=", line);
        }
    }

    [Fact]
    public async Task List_LimitZero_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1"));

        var (code, _, err) = await Run(db, "list", "--messages", "--limit", "0");

        Assert.Equal(2, code);
        Assert.Contains("--limit must be a positive integer", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_BinaryPayload_PrintsBase64()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("bin") with { Payload = [0xFF, 0xFE, 0x00] });

        var (code, output, _) = await Run(db, "show", "bin");

        Assert.Equal(0, code);
        Assert.Contains("(binary) //4A", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_NonJsonText_PrintsRawText()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("txt", payload: "hello world"));

        var (code, output, _) = await Run(db, "show", "txt");

        Assert.Equal(0, code);
        Assert.Contains("payload:" + Environment.NewLine + "hello world", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_NotFound_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1"));

        var (code, _, err) = await Run(db, "show", "missing");

        Assert.Equal(2, code);
        Assert.Equal("error: message 'missing' not found" + Environment.NewLine, err);
    }

    [Fact]
    public async Task Show_WrongSource_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", source: "orders"));

        var (code, _, err) = await Run(db, "show", "m1", "--source", "billing");

        Assert.Equal(2, code);
        Assert.Contains("message 'm1' not found in source 'billing'", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_MissingId_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1"));

        var (code, _, err) = await Run(db, "show");

        Assert.Equal(2, code);
        Assert.Contains("show requires a message id", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_MatchingPayload_ReturnsZero()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", payload: """{"id":1}"""));
        var schema = Path.Combine(db.Directory, "schema.json");
        await File.WriteAllTextAsync(schema, """{"type":"object","required":["id"],"properties":{"id":{"type":"integer"}}}""");

        var (code, output, _) = await Run(db, "diff", "m1", "--schema", schema);

        Assert.Equal(0, code);
        Assert.Contains("payload matches schema", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_OnlyExtraProperty_ReturnsZeroWithPlusLine()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", payload: """{"id":1,"note":"x"}"""));
        var schema = Path.Combine(db.Directory, "schema.json");
        await File.WriteAllTextAsync(schema, """{"type":"object","properties":{"id":{"type":"integer"}}}""");

        var (code, output, _) = await Run(db, "diff", "m1", "--schema", schema);

        Assert.Equal(0, code);
        Assert.Contains("+ $.note  ExtraProperty", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_MissingSchemaOption_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));

        var (code, _, err) = await Run(db, "diff", "m1");

        Assert.Equal(2, code);
        Assert.Contains("diff requires --schema", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_SchemaFileMissing_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));

        var (code, _, err) = await Run(db, "diff", "m1", "--schema", Path.Combine(db.Directory, "absent.json"));

        Assert.Equal(2, code);
        Assert.Contains("schema file not found:", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_SchemaInvalidJson_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        var schema = Path.Combine(db.Directory, "schema.json");
        await File.WriteAllTextAsync(schema, "{oops");

        var (code, _, err) = await Run(db, "diff", "m1", "--schema", schema);

        Assert.Equal(2, code);
        Assert.Contains("schema is not valid JSON:", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_WithoutOutOrDryRun_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1"));

        var (code, _, err) = await Run(db, "replay");

        Assert.Equal(2, code);
        Assert.Contains("replay requires --out", err, StringComparison.Ordinal);
        Assert.Single(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task Replay_Keep_LeavesMessageAndIncrementsReplayCount()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1", "fpA"));
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (code, _, _) = await Run(db, "replay", "--out", outFile, "--keep");

        Assert.Equal(0, code);
        var message = await db.Store.GetAsync("1", "orders");
        Assert.NotNull(message);
        Assert.Equal(1, message.ReplayCount);
        Assert.Single(await File.ReadAllLinesAsync(outFile));
    }

    [Fact]
    public async Task Replay_Max_LimitsReplayedAndReportsSkipped()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("newest", lastSeen: Samples.T0));
        await db.Store.UpsertAsync(Samples.Message("oldest", lastSeen: Samples.T0.AddDays(-2)));
        await db.Store.UpsertAsync(Samples.Message("middle", lastSeen: Samples.T0.AddDays(-1)));
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (code, output, _) = await Run(db, "replay", "--out", outFile, "--max", "2");

        Assert.Equal(0, code);
        Assert.Contains("replayed=2 failed=0 skipped=1", output, StringComparison.Ordinal);
        var lines = await File.ReadAllLinesAsync(outFile);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"messageId\":\"oldest\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"messageId\":\"middle\"", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_MaxReplays_SkipsExhaustedMessages()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        await db.Store.MarkReplayedAsync("m1", "orders");
        await db.Store.MarkReplayedAsync("m1", "orders");
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (code, output, _) = await Run(db, "replay", "--out", outFile, "--max-replays", "2");

        Assert.Equal(0, code);
        Assert.Contains("replayed=0 failed=0 skipped=1", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_AppendsToExistingFile()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1", "fpA"));
        await db.Store.UpsertAsync(Samples.Message("2", "fpB"));
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (firstCode, _, _) = await Run(db, "replay", "--filter", "fingerprint=fpA", "--out", outFile);
        var (secondCode, _, _) = await Run(db, "replay", "--filter", "fingerprint=fpB", "--out", outFile);

        Assert.Equal(0, firstCode);
        Assert.Equal(0, secondCode);
        var lines = await File.ReadAllLinesAsync(outFile);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"messageId\":\"1\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"messageId\":\"2\"", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_JsonLine_HasHeadersIncludingQuarantineMarkers()
    {
        using var db = new TempDatabase();
        var payload = """{"id":1}""";
        await db.Store.UpsertAsync(Samples.Message("1", "fpA", payload: payload));
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (code, _, _) = await Run(db, "replay", "--out", outFile);

        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(Assert.Single(await File.ReadAllLinesAsync(outFile)));
        var headers = doc.RootElement.GetProperty("headers");
        Assert.Equal("fpA", headers.GetProperty("x-quarantine-fingerprint").GetString());
        Assert.Equal("1", headers.GetProperty("x-quarantine-replay").GetString());
        Assert.Equal("application/json", headers.GetProperty("content-type").GetString());
        Assert.Equal(Encoding.UTF8.GetBytes(payload), Convert.FromBase64String(doc.RootElement.GetProperty("payloadBase64").GetString()!));
    }

    [Fact]
    public async Task Replay_NothingMatches_ReturnsZero()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1", source: "orders"));
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (code, output, _) = await Run(db, "replay", "--filter", "source=nope", "--out", outFile);

        Assert.Equal(0, code);
        Assert.Contains("replayed=0 failed=0 skipped=0", output, StringComparison.Ordinal);
        Assert.Single(await db.Store.ListAsync(QuarantineFilter.All));
    }

    [Fact]
    public async Task Purge_DryRun_DeletesNothing()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("old", lastSeen: Samples.T0.AddDays(-8)));

        var (code, output, _) = await Run(db, "purge", "--older-than", "7d", "--dry-run");

        Assert.Equal(0, code);
        Assert.Contains("would purge 1 message(s)", output, StringComparison.Ordinal);
        Assert.NotNull(await db.Store.GetAsync("old", "orders"));
    }
}
