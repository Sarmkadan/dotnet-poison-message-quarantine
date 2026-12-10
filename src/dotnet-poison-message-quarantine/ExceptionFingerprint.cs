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

    /// <summary>Normalizes an exception message by replacing volatile tokens with placeholders.</summary>
    public static string NormalizeMessage(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var result = GuidRegex().Replace(message, "<guid>");
        result = QuotedRegex().Replace(result, "'<value>'");
        result = HexRegex().Replace(result, "<hex>");
        result = NumberRegex().Replace(result, "<n>");
        return result.Trim();
    }

    /// <summary>Computes a 16-character hexadecimal fingerprint.</summary>
    public static string Compute(Exception exception)
    {
        var sb = new StringBuilder();
        foreach (var ex in Flatten(exception))
        {
            sb.Append(ex.GetType().FullName).Append('|');
            sb.Append(NormalizeMessage(ex.Message)).Append('|');
            sb.Append(TopFrame(ex)).Append('\n');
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

    internal static string TopFrame(Exception exception)
    {
        var trace = new System.Diagnostics.StackTrace(exception, false);
        var frame = trace.FrameCount > 0 ? trace.GetFrame(0) : null;
        var method = frame?.GetMethod();
        return method is null ? string.Empty : $"{method.DeclaringType?.FullName}.{method.Name}";
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"'[^']*'|""[^""]*""")]
    private static partial Regex QuotedRegex();

    [GeneratedRegex(@"\b0x[0-9a-fA-F]+\b")]
    private static partial Regex HexRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
