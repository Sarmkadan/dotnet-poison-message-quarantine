using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PoisonMessageQuarantine.Cli;

/// <summary>Implements the <c>quarantine</c> command-line tool.</summary>
#pragma warning disable CA1001 // The escaping wrappers do not own the caller's writers, so nothing is disposed here.
internal sealed class CliApp(TextWriter rawStdout, TextWriter rawStderr, TimeProvider clock)
{
    // Stored data (ids, headers, exception messages, payloads) is untrusted; escape control characters on output.
    private readonly TextWriter stdout = new ControlCharEscapingWriter(rawStdout);
    private readonly TextWriter stderr = new ControlCharEscapingWriter(rawStderr);

    private const string Usage = """
        usage: quarantine <command> [options]   (--db <path>, default $QUARANTINE_DB or ./quarantine.db)

          list [--messages] [--filter k=v,...] [--limit N]   group failures by fingerprint (or list messages)
          show <message-id> [--source S]                     print payload, headers and exception chain
          diff <message-id> --schema <file> [--source S]     compare payload with a JSON schema
          replay [--filter k=v,...] --out <file.jsonl> [--max N] [--max-replays N] [--keep] [--dry-run]
          purge --older-than <30m|12h|7d|2w> [--dry-run]

        filter keys: fingerprint, source, type, kind
        """;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
        {
            await stdout.WriteLineAsync(Usage).ConfigureAwait(false);
            return args.Count == 0 ? 1 : 0;
        }

        try
        {
            var parsed = CommandLineArgs.Parse(args);
            if (!IsKnownCommand(parsed.Command))
            {
                throw new CliException($"unknown command '{parsed.Command}'");
            }

            var dbPath = ResolveDatabasePath(parsed);
            EnsureDatabaseExists(dbPath);
            var store = new SqliteQuarantineStore(dbPath);
            return parsed.Command switch
            {
                "list" => await ListAsync(store, parsed, cancellationToken).ConfigureAwait(false),
                "show" => await ShowAsync(store, parsed, cancellationToken).ConfigureAwait(false),
                "diff" => await DiffAsync(store, parsed, cancellationToken).ConfigureAwait(false),
                "replay" => await ReplayAsync(store, parsed, cancellationToken).ConfigureAwait(false),
                "purge" => await PurgeAsync(store, parsed, cancellationToken).ConfigureAwait(false),
                _ => throw new CliException($"unknown command '{parsed.Command}'"),
            };
        }
        catch (CliException ex)
        {
            return await FailAsync(ex.Message).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            return await FailAsync($"database error: {ex.Message}").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return await FailAsync(ex.Message).ConfigureAwait(false);
        }
    }

    private static bool IsKnownCommand(string command) =>
        command is "list" or "show" or "diff" or "replay" or "purge";

    /// <summary>Resolves the database path from <c>--db</c>, then <c>QUARANTINE_DB</c>, then <c>quarantine.db</c>.</summary>
    /// <exception cref="CliException">The <c>--db</c> value is empty or whitespace.</exception>
    private static string ResolveDatabasePath(CommandLineArgs parsed)
    {
        var option = parsed.Get("--db");
        if (option is not null)
        {
            return string.IsNullOrWhiteSpace(option) ? throw new CliException("--db requires a path") : option;
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("QUARANTINE_DB");
        return string.IsNullOrWhiteSpace(fromEnvironment) ? "quarantine.db" : fromEnvironment;
    }

    /// <summary>
    /// Fails when a plain path does not name an existing file, so a mistyped path does not silently create an empty
    /// database. Values containing <c>=</c> are connection strings and are passed through to the store.
    /// </summary>
    private static void EnsureDatabaseExists(string dbPath)
    {
        if (!dbPath.Contains('=', StringComparison.Ordinal) && !File.Exists(dbPath))
        {
            throw new CliException($"database not found: {Path.GetFullPath(dbPath)}");
        }
    }

    private async Task<int> FailAsync(string message)
    {
        await stderr.WriteLineAsync($"error: {message}").ConfigureAwait(false);
        return 2;
    }

    private async Task<int> ListAsync(SqliteQuarantineStore store, CommandLineArgs args, CancellationToken ct)
    {
        var filter = CommandLineArgs.ParseFilter(args.Get("--filter")) with { Limit = args.GetInt("--limit") };
        if (args.Has("--messages"))
        {
            var messages = await store.ListAsync(filter, ct).ConfigureAwait(false);
            foreach (var m in messages)
            {
                await stdout.WriteLineAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{m.MessageId}\t{m.Source}\t{m.Fingerprint}\t{m.Kind}\tattempts={m.Attempts}\tlast={m.LastSeen:u}")).ConfigureAwait(false);
            }

            await stdout.WriteLineAsync($"{messages.Count} message(s)").ConfigureAwait(false);
            return 0;
        }

        var groups = await store.GroupAsync(filter, ct).ConfigureAwait(false);
        foreach (var g in groups)
        {
            await stdout.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"{g.Fingerprint}  {g.Count,6}  {g.ExceptionType}: {Truncate(g.SampleMessage, 80)}  (last {g.LastSeen:u})")).ConfigureAwait(false);
        }

        await stdout.WriteLineAsync($"{groups.Sum(g => g.Count)} message(s) in {groups.Count} fingerprint group(s)").ConfigureAwait(false);
        return 0;
    }

    private async Task<int> ShowAsync(SqliteQuarantineStore store, CommandLineArgs args, CancellationToken ct)
    {
        var message = await FindAsync(store, args, ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"id:          {message.MessageId}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"source:      {message.Source}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"fingerprint: {message.Fingerprint}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"kind:        {message.Kind}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"attempts:    {message.Attempts}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"replays:     {message.ReplayCount}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"first seen:  {message.FirstSeen:u}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"last seen:   {message.LastSeen:u}");
        sb.AppendLine("headers:");
        foreach (var (key, value) in message.Headers.OrderBy(h => h.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {key}: {value}");
        }

        sb.AppendLine("exception chain:");
        var depth = 0;
        foreach (var ex in message.ExceptionChain)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {new string(' ', depth * 2)}{ex.Type}: {ex.Message}");
            if (ex.TopFrame.Length > 0)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {new string(' ', depth * 2)}  at {ex.TopFrame}");
            }

            depth++;
        }

        sb.AppendLine("payload:");
        sb.AppendLine(PrettyPayload(message.Payload));
        await stdout.WriteAsync(sb.ToString()).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> DiffAsync(SqliteQuarantineStore store, CommandLineArgs args, CancellationToken ct)
    {
        var schemaPath = args.Get("--schema") ?? throw new CliException("diff requires --schema <file>");
        if (!File.Exists(schemaPath))
        {
            throw new CliException($"schema file not found: {schemaPath}");
        }

        var message = await FindAsync(store, args, ct).ConfigureAwait(false);
        var schema = await File.ReadAllTextAsync(schemaPath, ct).ConfigureAwait(false);
        IReadOnlyList<SchemaDifference> diffs;
        try
        {
            diffs = PayloadSchemaDiff.Compare(message.PayloadText, schema);
        }
        catch (JsonException ex)
        {
            throw new CliException($"schema is not valid JSON: {ex.Message}");
        }

        if (diffs.Count == 0)
        {
            await stdout.WriteLineAsync("payload matches schema").ConfigureAwait(false);
            return 0;
        }

        foreach (var d in diffs)
        {
            await stdout.WriteLineAsync($"{(d.IsError ? "-" : "+")} {d.Path}  {d.Kind}: {d.Detail}").ConfigureAwait(false);
        }

        return diffs.Any(d => d.IsError) ? 1 : 0;
    }

    private async Task<int> ReplayAsync(SqliteQuarantineStore store, CommandLineArgs args, CancellationToken ct)
    {
        var dryRun = args.Has("--dry-run");
        var outPath = args.Get("--out");
        if (outPath is null && !dryRun)
        {
            throw new CliException("replay requires --out <file.jsonl> (or --dry-run)");
        }

        var policy = new ReplayPolicy
        {
            Filter = CommandLineArgs.ParseFilter(args.Get("--filter")),
            MaxMessages = args.GetInt("--max") ?? int.MaxValue,
            MaxReplaysPerMessage = args.GetInt("--max-replays") ?? 3,
            RemoveOnSuccess = !args.Has("--keep"),
            DryRun = dryRun,
        };

        // A dry run never invokes the target, so the sink is not written to and no file is created.
        await using var sink = dryRun ? new JsonLinesReplaySink(Stream.Null) : new JsonLinesReplaySink(outPath!);
        var report = await ReplayToSinkAsync(store, policy, sink, ct).ConfigureAwait(false);

        foreach (var id in report.ReplayedIds)
        {
            await stdout.WriteLineAsync($"{(dryRun ? "would replay" : "replayed")} {id}").ConfigureAwait(false);
        }

        foreach (var id in report.FailedIds)
        {
            await stderr.WriteLineAsync($"failed {id}").ConfigureAwait(false);
        }

        await stdout.WriteLineAsync($"replayed={report.Replayed} failed={report.Failed} skipped={report.Skipped}").ConfigureAwait(false);
        return report.Failed > 0 ? 1 : 0;
    }

    /// <summary>
    /// Replays matching messages into <paramref name="sink"/>. A sink I/O failure aborts the run before the message
    /// that failed is removed or charged a replay, so the remaining messages keep their replay budget.
    /// </summary>
    /// <exception cref="CliException">The sink could not be written; the message names the sink's destination.</exception>
    internal static async Task<ReplayReport> ReplayToSinkAsync(
        IQuarantineStore store,
        ReplayPolicy policy,
        JsonLinesReplaySink sink,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? sinkFailure = null;

        try
        {
            // The replayer must see the linked token: it only rethrows cancellation it was given.
            return await new QuarantineReplayer(store).ReplayAsync(
                policy,
                async (envelope, token) =>
                {
                    try
                    {
                        await sink.WriteAsync(envelope, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        sinkFailure = ex;
                        linked.Cancel();
                        throw new OperationCanceledException(linked.Token);
                    }
                },
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sinkFailure is not null)
        {
            throw new CliException($"cannot write to {sink.Destination}: {sinkFailure.Message}");
        }
    }

    private async Task<int> PurgeAsync(SqliteQuarantineStore store, CommandLineArgs args, CancellationToken ct)
    {
        var olderThan = args.Get("--older-than") ?? throw new CliException("purge requires --older-than <duration>");
        var cutoff = clock.GetUtcNow() - CommandLineArgs.ParseDuration(olderThan);
        if (args.Has("--dry-run"))
        {
            var matching = await store.ListAsync(new QuarantineFilter { LastSeenBefore = cutoff }, ct).ConfigureAwait(false);
            await stdout.WriteLineAsync($"would purge {matching.Count} message(s) last seen before {cutoff:u}").ConfigureAwait(false);
            return 0;
        }

        var deleted = await store.PurgeAsync(cutoff, ct).ConfigureAwait(false);
        await stdout.WriteLineAsync($"purged {deleted} message(s) last seen before {cutoff:u}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<QuarantinedMessage> FindAsync(SqliteQuarantineStore store, CommandLineArgs args, CancellationToken ct)
    {
        var id = args.Positionals.Count > 0 ? args.Positionals[0] : throw new CliException($"{args.Command} requires a message id");
        var source = args.Get("--source");
        if (source is not null)
        {
            return await store.GetAsync(id, source, ct).ConfigureAwait(false)
                ?? throw new CliException($"message '{id}' not found in source '{source}'");
        }

        // Two rows are enough to tell "not found", "unique" and "ambiguous" apart without loading every match.
        var matches = await store.ListAsync(new QuarantineFilter { MessageId = id, Limit = 2 }, ct).ConfigureAwait(false);
        return matches.Count switch
        {
            0 => throw new CliException($"message '{id}' not found"),
            1 => matches[0],
            _ => throw new CliException($"message '{id}' exists in several sources ({string.Join(", ", matches.Select(m => m.Source))}); pass --source"),
        };
    }

    private static string PrettyPayload(byte[] payload)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return "  (binary) " + Convert.ToBase64String(payload);
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(doc.RootElement, Indented);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        if (max < 3)
        {
            return max <= 0 ? string.Empty : "..."[..max];
        }

        var cut = max - 3;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "...");
    }
}
#pragma warning restore CA1001
