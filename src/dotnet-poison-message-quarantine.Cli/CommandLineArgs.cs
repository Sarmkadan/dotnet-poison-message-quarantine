using System.Globalization;

namespace PoisonMessageQuarantine.Cli;

/// <summary>Minimal parser for <c>command [positional...] [--name value] [--flag]</c> style arguments.</summary>
internal sealed class CommandLineArgs
{
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "--dry-run", "--keep", "--messages", "--json" };

    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    private CommandLineArgs(string command, List<string> positionals)
    {
        Command = command;
        Positionals = positionals;
    }

    public string Command { get; }

    public IReadOnlyList<string> Positionals { get; }

    public static CommandLineArgs Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            throw new CliException("missing command");
        }

        var parsed = new CommandLineArgs(args[0], []);
        var positionals = (List<string>)parsed.Positionals;
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positionals.Add(arg);
                continue;
            }

            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                parsed._options[arg[..eq]] = arg[(eq + 1)..];
            }
            else if (Flags.Contains(arg))
            {
                parsed._flags.Add(arg);
            }
            else if (i + 1 < args.Count)
            {
                parsed._options[arg] = args[++i];
            }
            else
            {
                throw new CliException($"option {arg} requires a value");
            }
        }

        return parsed;
    }

    public string? Get(string name) => _options.TryGetValue(name, out var value) ? value : null;

    public bool Has(string flag) => _flags.Contains(flag);

    public int? GetInt(string name)
    {
        var value = Get(name);
        if (value is null)
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : throw new CliException($"{name} must be a positive integer");
    }

    /// <summary>Parses durations like <c>30m</c>, <c>12h</c>, <c>7d</c>, <c>2w</c>.</summary>
    public static TimeSpan ParseDuration(string text)
    {
        if (text.Length >= 2
            && double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
            && amount >= 0)
        {
            switch (char.ToLowerInvariant(text[^1]))
            {
                case 's': return TimeSpan.FromSeconds(amount);
                case 'm': return TimeSpan.FromMinutes(amount);
                case 'h': return TimeSpan.FromHours(amount);
                case 'd': return TimeSpan.FromDays(amount);
                case 'w': return TimeSpan.FromDays(amount * 7);
            }
        }

        throw new CliException($"invalid duration '{text}' (use e.g. 30m, 12h, 7d, 2w)");
    }

    /// <summary>Parses <c>key=value,key=value</c> filters (fingerprint, source, type, kind).</summary>
    public static QuarantineFilter ParseFilter(string? text)
    {
        var filter = QuarantineFilter.All;
        if (string.IsNullOrWhiteSpace(text))
        {
            return filter;
        }

        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                throw new CliException($"invalid filter term '{part}' (expected key=value)");
            }

            var key = part[..eq].Trim().ToLowerInvariant();
            var value = part[(eq + 1)..].Trim();
            filter = key switch
            {
                "fingerprint" or "fp" => filter with { Fingerprint = value },
                "source" => filter with { Source = value },
                "type" or "exception" => filter with { ExceptionType = value },
                "kind" => filter with
                {
                    Kind = Enum.TryParse<FailureKind>(value, true, out var kind) ? kind : throw new CliException($"unknown kind '{value}'"),
                },
                _ => throw new CliException($"unknown filter key '{key}'"),
            };
        }

        return filter;
    }
}

/// <summary>Raised for user errors; printed without a stack trace.</summary>
internal sealed class CliException(string message) : Exception(message);
