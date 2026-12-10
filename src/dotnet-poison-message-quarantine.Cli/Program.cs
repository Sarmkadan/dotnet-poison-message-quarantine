using PoisonMessageQuarantine.Cli;

return await new CliApp(Console.Out, Console.Error, TimeProvider.System).RunAsync(args).ConfigureAwait(false);
