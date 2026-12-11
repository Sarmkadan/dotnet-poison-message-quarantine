using System.Globalization;
using System.Text;

namespace PoisonMessageQuarantine.Cli;

/// <summary>
/// Wraps a writer so that control and bidirectional-override characters from stored data are printed as visible
/// escapes (<c>\xNN</c> or <c>\uNNNN</c>) instead of being interpreted by the operator's terminal. Line feeds, tabs
/// and CRLF pairs inside a single write call pass through unchanged. The inner writer is not disposed.
/// </summary>
internal sealed class ControlCharEscapingWriter(TextWriter inner) : TextWriter
{
    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value) => inner.Write(Escape([value]));

    public override void Write(string? value) => inner.Write(value is null ? null : Escape(value));

    public override void Write(ReadOnlySpan<char> buffer) => inner.Write(Escape(buffer));

    public override void WriteLine(string? value) => inner.WriteLine(value is null ? null : Escape(value));

    public override Task WriteAsync(char value) => inner.WriteAsync(Escape([value]));

    public override Task WriteAsync(string? value) => inner.WriteAsync(value is null ? null : Escape(value));

    public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(Escape(buffer.Span).AsMemory(), cancellationToken);

    public override Task WriteLineAsync(string? value) => inner.WriteLineAsync(value is null ? null : Escape(value));

    public override Task WriteLineAsync() => inner.WriteLineAsync();

    public override void Flush() => inner.Flush();

    public override Task FlushAsync() => inner.FlushAsync();

    /// <summary>Returns <paramref name="text"/> with every character that a terminal could interpret replaced by its escape.</summary>
    internal static string Escape(ReadOnlySpan<char> text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\n' or '\t' || (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n'))
            {
                sb.Append(c);
            }
            else if (c < 0x20 || c is >= '\u007F' and <= '\u009F')
            {
                sb.Append(CultureInfo.InvariantCulture, $"\\x{(int)c:X2}");
            }
            else if (c is '\u2028' or '\u2029' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069')
            {
                sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
