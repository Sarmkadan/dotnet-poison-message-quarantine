using PoisonMessageQuarantine.Cli;

namespace PoisonMessageQuarantine.Tests;

public class CliOutputSafetyTests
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
    public async Task List_MessageIdWithEscapeSequence_IsEscaped()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("\u001b[2Jevil"));

        var (code, output, _) = await Run(db, "list", "--messages");

        Assert.Equal(0, code);
        Assert.Contains("\\x1B[2Jevil", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', output);
    }

    [Fact]
    public async Task Show_HeaderAndExceptionWithControlChars_AreEscaped()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(new QuarantinedMessage
        {
            MessageId = "m1",
            Source = "orders",
            Payload = "{}"u8.ToArray(),
            Headers = new Dictionary<string, string> { ["x-note"] = "a\rb" },
            ExceptionChain = [new ExceptionInfo("System.FormatException", "bad\u0007 \u202Eevil", "Handler.Run", null)],
            Fingerprint = "fp1",
            Kind = FailureKind.Permanent,
            Attempts = 1,
            FirstSeen = Samples.T0,
            LastSeen = Samples.T0,
        });

        var (code, output, _) = await Run(db, "show", "m1");

        Assert.Equal(0, code);
        Assert.Contains("a\\x0Db", output, StringComparison.Ordinal);
        Assert.Contains("bad\\x07 \\u202Eevil", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\u0007', output);
        Assert.DoesNotContain('\u202E', output);
        Assert.DoesNotContain("\r", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_NonJsonPayloadWithEscape_IsEscaped()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", payload: "hi\u001b]0;title\u0007"));

        var (code, output, _) = await Run(db, "show", "m1");

        Assert.Equal(0, code);
        Assert.Contains("hi\\x1B]0;title\\x07", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', output);
        Assert.DoesNotContain('\u0007', output);
    }

    [Fact]
    public async Task Show_JsonPayload_NewlinesAndIndentationPreserved()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", payload: """{"a":1}"""));

        var (code, output, _) = await Run(db, "show", "m1");

        Assert.Equal(0, code);
        Assert.Contains("{\n  \"a\": 1\n}", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Error_EchoedArgument_IsEscaped()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("other"));

        var (code, _, err) = await Run(db, "show", "\u001b[31mx");

        Assert.Equal(2, code);
        Assert.Contains("\\x1B[31mx", err, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', err);
    }

    [Theory]
    [InlineData("a\tb\n", "a\tb\n")]
    [InlineData("a\r\nb", "a\r\nb")]
    [InlineData("a\rb", "a\\x0Db")]
    [InlineData("\u0000", "\\x00")]
    [InlineData("\u007F", "\\x7F")]
    [InlineData("\u009B", "\\x9B")]
    [InlineData("\u2028", "\\u2028")]
    [InlineData("\u202E", "\\u202E")]
    [InlineData("\u2066", "\\u2066")]
    [InlineData("plain text", "plain text")]
    public void Writer_Escapes(string input, string expected)
    {
        using var inner = new StringWriter();
        using (var writer = new ControlCharEscapingWriter(inner))
        {
            writer.Write(input);
        }

        Assert.Equal(expected, inner.ToString());
    }

    [Fact]
    public async Task Writer_WriteLineAsync_EscapesAndTerminatesLine()
    {
        using var inner = new StringWriter();
        var writer = new ControlCharEscapingWriter(inner);

        await writer.WriteLineAsync("x\u001by");
        await writer.FlushAsync();

        Assert.Equal("x\\x1By" + inner.NewLine, inner.ToString());
    }
}
