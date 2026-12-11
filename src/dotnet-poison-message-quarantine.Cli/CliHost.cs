namespace PoisonMessageQuarantine.Cli;

internal static class CliHost
{
    private const int CancelledExitCode = 130;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter stdout, TextWriter stderr, TimeProvider clock, CancellationToken cancellationToken)
    {
        try
        {
            return await new CliApp(stdout, stderr, clock).RunAsync(args, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await stderr.WriteLineAsync("cancelled").ConfigureAwait(false);
            return CancelledExitCode;
        }
    }
}
