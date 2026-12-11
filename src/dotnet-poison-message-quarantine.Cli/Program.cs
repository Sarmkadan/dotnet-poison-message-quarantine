using System.Runtime.InteropServices;
using PoisonMessageQuarantine.Cli;

using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler onCancelKeyPress = (_, context) =>
{
    context.Cancel = true;
    cancellation.Cancel();
};
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    cancellation.Cancel();
});

Console.CancelKeyPress += onCancelKeyPress;
try
{
    return await CliHost.RunAsync(args, Console.Out, Console.Error, TimeProvider.System, cancellation.Token).ConfigureAwait(false);
}
finally
{
    Console.CancelKeyPress -= onCancelKeyPress;
}
