using System.Text;
using System.Text.Json;

namespace PoisonMessageQuarantine.Cli;

/// <summary>Appends replayed messages to a JSON Lines destination, one flushed line per message.</summary>
internal sealed class JsonLinesReplaySink : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonLines = new() { WriteIndented = false };

    private readonly StreamWriter _writer;

    /// <summary>Opens <paramref name="path"/> for appending as UTF-8 without a byte order mark, creating it if needed.</summary>
    public JsonLinesReplaySink(string path)
        : this(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), path, leaveOpen: false)
    {
    }

    /// <summary>Writes to <paramref name="stream"/>, which stays open after the sink is disposed.</summary>
    public JsonLinesReplaySink(Stream stream)
        : this(stream, "output stream", leaveOpen: true)
    {
    }

    private JsonLinesReplaySink(Stream stream, string destination, bool leaveOpen)
    {
        Destination = destination;
        _writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen);
    }

    /// <summary>Gets the file path or a description of the stream, used in error messages.</summary>
    public string Destination { get; }

    /// <summary>Writes one message as a JSON line and flushes it to the underlying stream before returning.</summary>
    /// <exception cref="IOException">The underlying stream could not be written or flushed.</exception>
    public async Task WriteAsync(IMessageEnvelope envelope, CancellationToken cancellationToken)
    {
        var line = JsonSerializer.Serialize(
            new
            {
                messageId = envelope.MessageId,
                source = envelope.Source,
                headers = envelope.Headers,
                payloadBase64 = Convert.ToBase64String(envelope.Payload.Span),
            },
            JsonLines);
        await _writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _writer.DisposeAsync();
}
