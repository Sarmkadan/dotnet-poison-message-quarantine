using System.Text;
using System.Text.Json;
using PoisonMessageQuarantine.Cli;

namespace PoisonMessageQuarantine.Tests;

public class ReplaySinkTests
{
    [Fact]
    public async Task Write_IsVisibleOnDiskBeforeDispose()
    {
        using var db = new TempDatabase();
        var path = Path.Combine(db.Directory, "out.jsonl");
        await using var sink = new JsonLinesReplaySink(path);

        await sink.WriteAsync(Samples.Message("m1", payload: "{}").ToEnvelope(), CancellationToken.None);

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        var line = Assert.Single((await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var doc = JsonDocument.Parse(line);
        Assert.Equal("m1", doc.RootElement.GetProperty("messageId").GetString());
        Assert.Equal("e30=", doc.RootElement.GetProperty("payloadBase64").GetString());
    }

    [Fact]
    public async Task Write_AppendsToExistingFile()
    {
        using var db = new TempDatabase();
        var path = Path.Combine(db.Directory, "out.jsonl");
        await File.WriteAllTextAsync(path, "{\"messageId\":\"old\"}\n", new UTF8Encoding(false));

        await using (var sink = new JsonLinesReplaySink(path))
        {
            await sink.WriteAsync(Samples.Message("m1").ToEnvelope(), CancellationToken.None);
        }

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal((byte)'{', bytes[0]);
        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(2, lines.Length);
        Assert.Equal("{\"messageId\":\"old\"}", lines[0]);
        Assert.Contains("\"messageId\":\"m1\"", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task SinkIoFailure_AbortsRunWithoutBurningReplayBudget()
    {
        using var db = new TempDatabase();
        await db.Store.UpsertAsync(Samples.Message("m1", lastSeen: Samples.T0));
        await db.Store.UpsertAsync(Samples.Message("m2", lastSeen: Samples.T0.AddMinutes(1)));
        await db.Store.UpsertAsync(Samples.Message("m3", lastSeen: Samples.T0.AddMinutes(2)));
        await using var sink = new JsonLinesReplaySink(new FlushFailingStream(new MemoryStream(), failOnFlush: 2));

        var ex = await Assert.ThrowsAsync<CliException>(
            () => CliApp.ReplayToSinkAsync(db.Store, new ReplayPolicy(), sink, CancellationToken.None));

        Assert.Contains("cannot write to output stream", ex.Message, StringComparison.Ordinal);
        Assert.Null(await db.Store.GetAsync("m1", "orders"));
        Assert.Equal(0, (await db.Store.GetAsync("m2", "orders"))!.ReplayCount);
        Assert.Equal(0, (await db.Store.GetAsync("m3", "orders"))!.ReplayCount);
    }

    /// <summary>Memory stream whose flush fails with <see cref="IOException"/> on exactly one call, simulating a full disk.</summary>
    private sealed class FlushFailingStream(Stream inner, int failOnFlush) : Stream
    {
        private int _flushes;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
            if (++_flushes == failOnFlush)
            {
                throw new IOException("database or disk is full");
            }

            inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flush();
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
