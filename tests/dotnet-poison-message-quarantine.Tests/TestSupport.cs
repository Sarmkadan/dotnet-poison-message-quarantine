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

/// <summary>
/// Store that delegates to <paramref name="inner"/> except that <see cref="UpsertAsync"/> throws
/// <see cref="IOException"/> for messages selected by <paramref name="failWhen"/>.
/// </summary>
internal sealed class FaultyUpsertStore(IQuarantineStore inner, Func<QuarantinedMessage, bool> failWhen) : IQuarantineStore
{
    public Task UpsertAsync(QuarantinedMessage message, CancellationToken cancellationToken = default)
    {
        if (failWhen(message))
        {
            throw new IOException("database or disk is full");
        }

        return inner.UpsertAsync(message, cancellationToken);
    }

    public Task<QuarantinedMessage?> GetAsync(string messageId, string source, CancellationToken cancellationToken = default) =>
        inner.GetAsync(messageId, source, cancellationToken);

    public Task<IReadOnlyList<QuarantinedMessage>> ListAsync(QuarantineFilter filter, CancellationToken cancellationToken = default) =>
        inner.ListAsync(filter, cancellationToken);

    public Task<IReadOnlyList<FingerprintGroup>> GroupAsync(QuarantineFilter filter, CancellationToken cancellationToken = default) =>
        inner.GroupAsync(filter, cancellationToken);

    public Task<bool> RemoveAsync(string messageId, string source, CancellationToken cancellationToken = default) =>
        inner.RemoveAsync(messageId, source, cancellationToken);

    public Task MarkReplayedAsync(string messageId, string source, CancellationToken cancellationToken = default) =>
        inner.MarkReplayedAsync(messageId, source, cancellationToken);

    public Task<bool> TryClaimForReplayAsync(string messageId, string source, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default) =>
        inner.TryClaimForReplayAsync(messageId, source, leaseUntil, cancellationToken);

    public Task ReleaseReplayClaimAsync(string messageId, string source, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default) =>
        inner.ReleaseReplayClaimAsync(messageId, source, leaseUntil, cancellationToken);

    public Task<int> PurgeAsync(DateTimeOffset lastSeenBefore, CancellationToken cancellationToken = default) =>
        inner.PurgeAsync(lastSeenBefore, cancellationToken);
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
