using System.Text;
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
    public async Task List_TruncationNeverSplitsSurrogatePair()
    {
        using var db = new TempDatabase();
        var prefix = new string('a', 76);
        await db.Store.UpsertAsync(WithExceptionMessage("1", prefix + "\U0001F600 and more text after the emoji"));

        var (code, output, _) = await Run(db, "list");

        Assert.Equal(0, code);
        Assert.Contains(prefix + "...  (last", output, StringComparison.Ordinal);
        var roundTripped = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(output));
        Assert.Equal(output, roundTripped);
    }

    [Fact]
    public async Task List_MessageWithinWidth_IsNotTruncated()
    {
        using var db = new TempDatabase();
        var message = new string('b', 79);
        await db.Store.UpsertAsync(WithExceptionMessage("1", message));

        var (code, output, _) = await Run(db, "list");

        Assert.Equal(0, code);
        Assert.Contains(message + "  (last", output, StringComparison.Ordinal);
    }

    private static QuarantinedMessage WithExceptionMessage(string id, string exceptionMessage) => new()
    {
        MessageId = id,
        Source = "orders",
        Payload = Encoding.UTF8.GetBytes("{}"),
        Headers = new Dictionary<string, string>(),
        ExceptionChain = [new ExceptionInfo("System.FormatException", exceptionMessage, "Handler.Run", null)],
        Fingerprint = "fp-" + id,
        Kind = FailureKind.Permanent,
        Attempts = 1,
        FirstSeen = Samples.T0,
        LastSeen = Samples.T0,
    };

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
    public async Task Show_WithoutSource_FindsByIdInLargeStore()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("seed"));
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.Path}"))
        {
            await connection.OpenAsync();
            await using var transaction = (Microsoft.Data.Sqlite.SqliteTransaction)await connection.BeginTransactionAsync();
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO quarantined_messages (message_id, source, payload, headers, exception_chain, fingerprint, exception_type, kind, attempts, first_seen, last_seen, replay_count)
                VALUES ($id, 'bulk', X'7B7D', '{}', '[]', 'fp-bulk', 'System.FormatException', 'Permanent', 1, 0, 0, 0)
                """;
            var id = insert.CreateParameter();
            id.ParameterName = "$id";
            insert.Parameters.Add(id);
            for (var i = 0; i < 3000; i++)
            {
                id.Value = $"bulk-{i}";
                await insert.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }

        await db.Store.UpsertAsync(Samples.Message("dup", source: "a"));
        await db.Store.UpsertAsync(Samples.Message("dup", source: "b"));
        await db.Store.UpsertAsync(Samples.Message("target", source: "orders", payload: """{"id":7}"""));

        var (ambiguousCode, _, ambiguousErr) = await Run(db, "show", "dup");
        var (code, output, _) = await Run(db, "show", "target");
        var (missingCode, _, missingErr) = await Run(db, "show", "nope");

        Assert.Equal(2, ambiguousCode);
        Assert.Contains("several sources", ambiguousErr, StringComparison.Ordinal);
        Assert.Contains("--source", ambiguousErr, StringComparison.Ordinal);
        Assert.Equal(0, code);
        Assert.Contains("id:          target", output, StringComparison.Ordinal);
        Assert.Contains("\"id\": 7", output, StringComparison.Ordinal);
        Assert.Equal(2, missingCode);
        Assert.Contains("not found", missingErr, StringComparison.Ordinal);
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
    public async Task Diff_InvalidSchemaJson_ExitsWithCodeTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        var schema = Path.Combine(db.Directory, "schema.json");
        await File.WriteAllTextAsync(schema, "{oops");

        var (code, _, err) = await Run(db, "diff", "m1", "--schema", schema);

        Assert.Equal(2, code);
        Assert.Contains("schema is not valid JSON", err, StringComparison.Ordinal);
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

    [Fact]
    public async Task Replay_MisspelledFlag_FailsAndKeepsMessages()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1", "fpA", source: "orders"));
        await db.Store.UpsertAsync(Samples.Message("2", "fpB", source: "billing"));
        var outFile = Path.Combine(db.Directory, "out.jsonl");

        var (code, _, err) = await Run(db, "replay", "--out", outFile, "--dry-runn", "--filter", "source=orders");

        Assert.Equal(2, code);
        Assert.Contains("unknown option '--dry-runn'", err, StringComparison.Ordinal);
        Assert.Equal(2, (await db.Store.ListAsync(QuarantineFilter.All)).Count);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    public async Task Purge_ExtraPositional_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("old", lastSeen: Samples.T0.AddDays(-8)));

        var (code, _, err) = await Run(db, "purge", "--older-than", "7d", "extra");

        Assert.Equal(2, code);
        Assert.Contains("unexpected argument 'extra'", err, StringComparison.Ordinal);
        Assert.NotNull(await db.Store.GetAsync("old", "orders"));
    }

    [Fact]
    public async Task Replay_OptionValueLooksLikeOption_ReturnsTwo()
    {
        using var db = new TempDatabase();

        var (code, _, err) = await Run(db, "replay", "--out", "--keep");

        Assert.Equal(2, code);
        Assert.Contains("option --out requires a value", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_OptionEqualsForm_StillWorks()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", source: "orders"));

        var (code, output, _) = await Run(db, "show", "m1", "--source=orders");

        Assert.Equal(0, code);
        Assert.Contains("source:      orders", output, StringComparison.Ordinal);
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

    public static TheoryData<string, TimeSpan> ValidDurations => new()
    {
        { "45s", TimeSpan.FromSeconds(45) },
        { "1.5h", TimeSpan.FromMinutes(90) },
        { "2W", TimeSpan.FromDays(14) },
        { "0d", TimeSpan.Zero },
        { "36500d", TimeSpan.FromDays(36500) },
    };

    [Theory]
    [MemberData(nameof(ValidDurations))]
    public void ParseDuration_Valid(string text, TimeSpan expected)
    {
        Assert.Equal(expected, CommandLineArgs.ParseDuration(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("d")]
    [InlineData("7")]
    [InlineData("7x")]
    [InlineData("-1d")]
    [InlineData("NaNd")]
    [InlineData("Infinityd")]
    [InlineData("1e999d")]
    [InlineData("1e2d")]
    [InlineData("99999999999d")]
    [InlineData("36501d")]
    [InlineData(" 7d")]
    [InlineData("7 d")]
    [InlineData("1,5d")]
    public void ParseDuration_Invalid_ThrowsCliException(string text)
    {
        Assert.Throws<CliException>(() => CommandLineArgs.ParseDuration(text));
    }

    [Fact]
    public async Task Purge_HugeDuration_ReturnsExitCodeTwo()
    {
        using var db = new TempDatabase();

        var (code, _, err) = await Run(db, "purge", "--older-than", "800000d");

        Assert.Equal(2, code);
        Assert.StartsWith("error:", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_MissingDatabase_ReturnsTwoAndDoesNotCreateFile()
    {
        using var db = new TempDatabase();

        var (code, _, err) = await Run(db, "list");

        Assert.Equal(2, code);
        Assert.Contains("database not found", err, StringComparison.Ordinal);
        Assert.False(File.Exists(db.Path));
    }

    [Fact]
    public async Task List_FileIsNotADatabase_ReturnsTwo()
    {
        using var db = new TempDatabase();
        await File.WriteAllTextAsync(db.Path, new string('x', 4096));

        var (code, _, err) = await Run(db, "list");

        Assert.Equal(2, code);
        Assert.StartsWith("error:", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_OutPathIsDirectory_ReturnsTwoAndKeepsMessages()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("1"));

        var (code, _, err) = await Run(db, "replay", "--out", db.Directory);

        Assert.Equal(2, code);
        Assert.StartsWith("error:", err, StringComparison.Ordinal);
        var message = Assert.Single(await db.Store.ListAsync(QuarantineFilter.All));
        Assert.Equal(0, message.ReplayCount);
    }

    [Fact]
    public async Task UnknownCommand_MissingDatabase_StillReportsUnknownCommand()
    {
        using var db = new TempDatabase();

        var (code, _, err) = await Run(db, "frobnicate");

        Assert.Equal(2, code);
        Assert.Contains("unknown command", err, StringComparison.Ordinal);
    }
}
