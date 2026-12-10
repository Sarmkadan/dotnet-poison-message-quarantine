using PoisonMessageQuarantine;

namespace PoisonMessageQuarantine.Tests;

internal sealed class TempDatabase : IDisposable
{
    public TempDatabase()
    {
        Directory = System.IO.Path.Combine(AppContext.BaseDirectory, "testdata", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        Path = System.IO.Path.Combine(Directory, "quarantine.db");
        Store = new SqliteQuarantineStore(Path);
    }

    public string Directory { get; }

    public string Path { get; }

    public SqliteQuarantineStore Store { get; }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (IOException)
        {
        }
    }
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class Samples
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public static QuarantinedMessage Message(string id, string fingerprint = "fp1", string source = "orders", DateTimeOffset? lastSeen = null, string payload = "{}")
    {
        var seen = lastSeen ?? T0;
        return new QuarantinedMessage
        {
            MessageId = id,
            Source = source,
            Payload = System.Text.Encoding.UTF8.GetBytes(payload),
            Headers = new Dictionary<string, string> { ["content-type"] = "application/json" },
            ExceptionChain = [new ExceptionInfo("System.FormatException", "bad " + fingerprint, "Handler.Run", null)],
            Fingerprint = fingerprint,
            Kind = FailureKind.Permanent,
            Attempts = 1,
            FirstSeen = seen,
            LastSeen = seen,
        };
    }
}
