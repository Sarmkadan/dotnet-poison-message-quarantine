using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PoisonMessageQuarantine;

/// <summary>
/// Computes a stable fingerprint for an exception so that many failures with the same root cause
/// collapse into one group. Volatile parts (numbers, GUIDs, quoted values) are normalized away.
/// </summary>
public static partial class ExceptionFingerprint
{
    private const int MaxNormalizedLength = 2048;
    private const string TruncatedMarker = "<truncated>";

    /// <summary>Returns the exception and all nested inner/aggregate exceptions, outermost first.</summary>
    public static IEnumerable<Exception> Flatten(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current))
            {
                continue;
            }

            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }
    }

    /// <summary>
    /// Normalizes an exception message by replacing volatile tokens with placeholders. Only the first 2048 characters
    /// are normalized; a longer message is cut there and suffixed with <c>&lt;truncated&gt;</c>, so fingerprints of
    /// messages longer than 2048 characters change with this release.
    /// </summary>
    public static string NormalizeMessage(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var truncated = message.Length > MaxNormalizedLength;
        if (truncated)
        {
            message = message[..CutLength(message, MaxNormalizedLength)];
        }

        var result = GuidRegex().Replace(message, "<guid>");
        result = QuotedRegex().Replace(result, "'<value>'");
        result = HexRegex().Replace(result, "<hex>");
        result = NumberRegex().Replace(result, "<n>");
        result = result.Trim();
        if (!truncated)
        {
            return result;
        }

        if (result.Length > MaxNormalizedLength)
        {
            result = result[..CutLength(result, MaxNormalizedLength)];
        }

        return result + TruncatedMarker;
    }

    /// <summary>Returns the length of the prefix of <paramref name="text"/> to keep, never splitting a surrogate pair.</summary>
    private static int CutLength(string text, int maxLength) =>
        char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;

    /// <summary>Computes a 16-character hexadecimal fingerprint using <see cref="FingerprintOptions.Default"/>.</summary>
    public static string Compute(Exception exception) => Compute(exception, FingerprintOptions.Default);

    /// <summary>
    /// Computes a 16-character hexadecimal fingerprint, taking the frames for each exception in the chain
    /// as selected by <paramref name="options"/>. Fingerprints are only comparable when computed with the same options.
    /// </summary>
    public static string Compute(Exception exception, FingerprintOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sb = new StringBuilder();
        foreach (var ex in Flatten(exception))
        {
            sb.Append(ex.GetType().FullName).Append('|');
            sb.Append(NormalizeMessage(ex.Message)).Append('|');
            sb.Append(TopFrame(ex, options)).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash, 0, 8);
    }

    /// <summary>Computes a fingerprint from a captured exception chain (used when the live exception is gone).</summary>
    public static string Compute(IReadOnlyList<ExceptionInfo> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        var sb = new StringBuilder();
        foreach (var info in chain)
        {
            sb.Append(info.Type).Append('|');
            sb.Append(NormalizeMessage(info.Message)).Append('|');
            sb.Append(info.TopFrame).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash, 0, 8);
    }

    internal static string TopFrame(Exception exception) => TopFrame(exception, FingerprintOptions.Default);

    /// <summary>
    /// Formats the frames that identify where <paramref name="exception"/> was thrown: starting at the first frame
    /// outside the System.* and Microsoft.* namespaces, up to <see cref="FingerprintOptions.FrameDepth"/> frames.
    /// If every frame is framework code, the innermost frame is used so the failure still has a location.
    /// </summary>
    internal static string TopFrame(Exception exception, FingerprintOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.FrameDepth, 1);

        var frames = new System.Diagnostics.StackTrace(exception, false).GetFrames() ?? [];
        var methods = frames.Select(frame => frame.GetMethod()).OfType<MethodBase>().ToList();
        if (methods.Count == 0)
        {
            return string.Empty;
        }

        var start = methods.FindIndex(method => !IsFrameworkMethod(method));
        if (start < 0)
        {
            start = 0;
        }

        return string.Join(" -> ", methods.Skip(start).Take(options.FrameDepth).Select(FormatMethod));
    }

    private static bool IsFrameworkMethod(MethodBase method)
    {
        var ns = method.DeclaringType?.Namespace;
        return ns is not null && (IsWithin(ns, "System") || IsWithin(ns, "Microsoft"));
    }

    private static bool IsWithin(string ns, string root) =>
        ns == root || ns.StartsWith(root + ".", StringComparison.Ordinal);

    private static string FormatMethod(MethodBase method)
    {
        var name = UserMethodName(method);
        var type = method.DeclaringType;

        // Walk out of compiler-generated nesting (display classes, state machines) to the user's type.
        while (type?.DeclaringType is not null && type.Name.Contains('<', StringComparison.Ordinal))
        {
            type = type.DeclaringType;
        }

        return type is null ? name : $"{type.FullName}.{name}";
    }

    /// <summary>
    /// Maps compiler-generated names back to the user method: <c>&lt;Handle&gt;d__3.MoveNext</c> becomes
    /// <c>Handle</c>, and lambdas or local functions such as <c>&lt;Handle&gt;b__0_0</c> become <c>Handle</c>.
    /// </summary>
    private static string UserMethodName(MethodBase method)
    {
        var name = method.Name;
        if (name == "MoveNext" && method.DeclaringType?.Name is { } typeName)
        {
            var stateMachine = StateMachineTypeRegex().Match(typeName);
            if (stateMachine.Success)
            {
                name = stateMachine.Groups["name"].Value;
            }
        }

        var generated = CompilerNameRegex().Match(name);
        return generated.Success ? generated.Groups["name"].Value : name;
    }

    [GeneratedRegex(@"^<(?<name>.+)>d(__\d+)?$")]
    private static partial Regex StateMachineTypeRegex();

    [GeneratedRegex(@"^<(?<name>[^>]+)>")]
    private static partial Regex CompilerNameRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"(?<![\p{L}\p{N}>])'[^']*'(?![\p{L}\p{N}<])|""[^""]*""")]
    private static partial Regex QuotedRegex();

    [GeneratedRegex(@"\b0x[0-9a-fA-F]+\b")]
    private static partial Regex HexRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
