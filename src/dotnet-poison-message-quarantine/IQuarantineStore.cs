namespace PoisonMessageQuarantine;

/// <summary>Filter for querying quarantined messages. Null members are ignored.</summary>
public sealed record QuarantineFilter
{
    /// <summary>Gets an exact fingerprint to match.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>Gets an exact source to match.</summary>
    public string? Source { get; init; }

    /// <summary>Gets an exact message id to match, across all sources.</summary>
    public string? MessageId { get; init; }

    /// <summary>Gets a substring that must appear in the outermost exception type.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>Gets the failure kind to match.</summary>
    public FailureKind? Kind { get; init; }

    /// <summary>Gets an upper bound (exclusive) on <see cref="QuarantinedMessage.LastSeen"/>.</summary>
    public DateTimeOffset? LastSeenBefore { get; init; }

    /// <summary>Gets the maximum number of rows to return.</summary>
    public int? Limit { get; init; }

    /// <summary>A filter matching everything.</summary>
    public static QuarantineFilter All { get; } = new();
}

/// <summary>Summary of all quarantined messages sharing one exception fingerprint.</summary>
public sealed record FingerprintGroup(
    string Fingerprint,
    string ExceptionType,
    string SampleMessage,
    int Count,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

/// <summary>Persistent storage for quarantined messages.</summary>
public interface IQuarantineStore
{
    /// <summary>
    /// Inserts a message or, if a message with the same id and source is already quarantined, updates
    /// its attempts, exception chain, fingerprint and last-seen time while keeping first-seen.
    /// </summary>
    Task UpsertAsync(QuarantinedMessage message, CancellationToken cancellationToken = default);

    /// <summary>Gets one message by id and source.</summary>
    Task<QuarantinedMessage?> GetAsync(string messageId, string source, CancellationToken cancellationToken = default);

    /// <summary>Lists messages matching a filter, most recently seen first.</summary>
    Task<IReadOnlyList<QuarantinedMessage>> ListAsync(QuarantineFilter filter, CancellationToken cancellationToken = default);

    /// <summary>Groups messages by fingerprint, largest group first.</summary>
    Task<IReadOnlyList<FingerprintGroup>> GroupAsync(QuarantineFilter filter, CancellationToken cancellationToken = default);

    /// <summary>Removes one message. Returns true if it existed.</summary>
    Task<bool> RemoveAsync(string messageId, string source, CancellationToken cancellationToken = default);

    /// <summary>Increments the replay counter of a message.</summary>
    Task MarkReplayedAsync(string messageId, string source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically takes a replay lease on a message until <paramref name="leaseUntil"/>. Succeeds only if the
    /// message exists and holds no lease or its lease has already expired. Returns false if the message is
    /// missing or currently leased by another replayer.
    /// </summary>
    Task<bool> TryClaimForReplayAsync(string messageId, string source, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a lease taken by <see cref="TryClaimForReplayAsync"/>. Has no effect if the message is no longer
    /// leased until exactly <paramref name="leaseUntil"/>, so a lease that expired and was re-taken is left intact.
    /// </summary>
    Task ReleaseReplayClaimAsync(string messageId, string source, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default);

    /// <summary>Deletes all messages last seen before the given instant. Returns the number deleted.</summary>
    Task<int> PurgeAsync(DateTimeOffset lastSeenBefore, CancellationToken cancellationToken = default);
}
