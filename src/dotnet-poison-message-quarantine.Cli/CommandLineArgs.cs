using System.Globalization;

namespace PoisonMessageQuarantine.Cli;

/// <summary>Minimal parser for <c>command [positional...] [--name value] [--flag]</c> style arguments.</summary>
internal sealed class CommandLineArgs
{
    /// <summary>Options a known command accepts, and how many positional arguments it takes.</summary>
    private sealed record CommandSpec(string[] ValueOptions, string[] Flags, int Positionals);

    /// <summary>Flags accepted when the command is unknown; known commands use <see cref="CommandSpec.Flags"/>.</summary>
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "--dry-run", "--keep", "--messages" };

    /// <summary>Accepted by every command.</summary>
    private const string DbOption = "--db";

    private static readonly Dictionary<string, CommandSpec> Commands = new(StringComparer.Ordinal)
    {
        ["list"] = new(["--filter", "--limit"], ["--messages"], 0),
        ["show"] = new(["--source"], [], 1),
        ["diff"] = new(["--schema", "--source"], [], 1),
        ["replay"] = new(["--filter", "--out", "--max", "--max-replays"], ["--keep", "--dry-run"], 0),
        ["purge"] = new(["--older-than"], ["--dry-run"], 0),
    };

    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    private CommandLineArgs(string command, List<string> positionals)
    {
        Command = command;
        Positionals = positionals;
    }

    public string Command { get; }

    public IReadOnlyList<string> Positionals { get; }

    /// <summary>
    /// Parses the arguments. For the known commands, unrecognised options, options without a value and surplus
    /// positionals are rejected, so a typo cannot silently change what a destructive command does.
    /// Unknown commands are parsed leniently and reported later as <c>unknown command</c>.
    /// </summary>
    public static CommandLineArgs Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            throw new CliException("missing command");
        }

        var spec = Commands.GetValueOrDefault(args[0]);
        var parsed = new CommandLineArgs(args[0], []);
        var positionals = (List<string>)parsed.Positionals;
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (spec is not null && positionals.Count >= spec.Positionals)
                {
                    throw new CliException($"unexpected argument '{arg}'");
                }

                positionals.Add(arg);
                continue;
            }

            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            var name = eq > 0 ? arg[..eq] : arg;
            if (!IsKnown(spec, name))
            {
                throw new CliException($"unknown option '{name}' for '{args[0]}'");
            }

            if (IsFlag(spec, name))
            {
                if (eq > 0)
                {
                    throw new CliException($"option {name} does not take a value");
                }

                parsed._flags.Add(name);
            }
            else if (eq > 0)
            {
                parsed._options[name] = arg[(eq + 1)..];
            }
            else if (i + 1 < args.Count && (spec is null || !args[i + 1].StartsWith("--", StringComparison.Ordinal)))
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

    private static bool IsKnown(CommandSpec? spec, string name) =>
        spec is null || name == DbOption || spec.Flags.Contains(name) || spec.ValueOptions.Contains(name);

    private static bool IsFlag(CommandSpec? spec, string name) =>
        spec is null ? Flags.Contains(name) : spec.Flags.Contains(name);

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

    /// <summary>Largest accepted duration (100 years), so subtracting it from the current time cannot underflow.</summary>
    private static readonly TimeSpan MaxDuration = TimeSpan.FromDays(36500);

    /// <summary>
    /// Parses durations like <c>45s</c>, <c>30m</c>, <c>12h</c>, <c>7d</c>, <c>2w</c>. The number is a plain decimal
    /// (no sign, exponent or whitespace), the unit is case-insensitive, and the result is at most 36500 days.
    /// </summary>
    /// <exception cref="CliException">The text is not a finite non-negative number with a known unit, or exceeds 36500 days.</exception>
    public static TimeSpan ParseDuration(string text)
    {
        var invalid = new CliException($"invalid duration '{text}' (use e.g. 45s, 30m, 12h, 7d, 2w)");
        if (text.Length < 2
            || !double.TryParse(text[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
            || !double.IsFinite(amount))
        {
            throw invalid;
        }

        TimeSpan span;
        try
        {
            span = char.ToLowerInvariant(text[^1]) switch
            {
                's' => TimeSpan.FromSeconds(amount),
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                'd' => TimeSpan.FromDays(amount),
                'w' => TimeSpan.FromDays(amount * 7),
                _ => throw invalid,
            };
        }
        catch (OverflowException)
        {
            throw invalid;
        }

        return span > MaxDuration ? throw invalid : span;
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
