using PoisonMessageQuarantine.Cli;

namespace PoisonMessageQuarantine.Tests;

public class CliHostTests
{
    [Fact]
    public async Task Run_PreCancelledToken_Returns130AndWritesCancelled()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = await CliHost.RunAsync(["list", "--db", db.Path], stdout, stderr, new ManualClock(Samples.T0), cancellation.Token);

        Assert.Equal(130, code);
        Assert.Contains("cancelled", stderr.ToString(), StringComparison.Ordinal);
        Assert.Empty(stdout.ToString());
    }

    [Fact]
    public async Task Run_NotCancelled_ReturnsCommandExitCode()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1"));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = await CliHost.RunAsync(["list", "--db", db.Path], stdout, stderr, new ManualClock(Samples.T0), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("1 message(s)", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_UserError_StillReturnsTwo()
    {
        using var db = new TempDatabase();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = await CliHost.RunAsync(["purge", "--older-than", "7x", "--db", db.Path], stdout, stderr, new ManualClock(Samples.T0), CancellationToken.None);

        Assert.Equal(2, code);
    }
}
