namespace PoisonMessageQuarantine;

/// <summary>Controls which quarantined messages are replayed and what happens afterwards.</summary>
public sealed record ReplayPolicy
{
    /// <summary>Gets the filter selecting candidate messages.</summary>
    public QuarantineFilter Filter { get; init; } = QuarantineFilter.All;

    /// <summary>Gets the maximum number of messages to replay in one run.</summary>
    public int MaxMessages { get; init; } = int.MaxValue;

    /// <summary>Gets the maximum number of times a single message may be replayed; further candidates are skipped.</summary>
    public int MaxReplaysPerMessage { get; init; } = 3;

    /// <summary>Gets whether successfully replayed messages are removed from quarantine.</summary>
    public bool RemoveOnSuccess { get; init; } = true;

    /// <summary>Gets whether to only report what would be replayed.</summary>
    public bool DryRun { get; init; }
}

/// <summary>Outcome of a replay run.</summary>
public sealed record ReplayReport(int Replayed, int Failed, int Skipped, IReadOnlyList<string> ReplayedIds, IReadOnlyList<string> FailedIds);

/// <summary>Moves quarantined messages back to a target handler or publisher according to a <see cref="ReplayPolicy"/>.</summary>
public sealed class QuarantineReplayer
{
    /// <summary>How long a message stays claimed by one replayer; bounds the wait if that replayer crashes mid-delivery.</summary>
    private static readonly TimeSpan ReplayLease = TimeSpan.FromMinutes(5);

    private readonly IQuarantineStore _store;
    private readonly QuarantineMetrics? _metrics;

    /// <summary>Creates a replayer.</summary>
    public QuarantineReplayer(IQuarantineStore store, QuarantineMetrics? metrics = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _metrics = metrics;
    }

    /// <summary>
    /// Replays matching messages into <paramref name="target"/>. A target may be a decorated consumer from
    /// <see cref="QuarantineConsumer.ConsumeWithQuarantine"/>, which reports a failure by writing the message back
    /// into quarantine instead of throwing; such a message is detected by a changed <see cref="QuarantinedMessage.LastSeen"/>
    /// or <see cref="QuarantinedMessage.Attempts"/> and is kept and counted as failed. Cancellation is honoured between
    /// messages only; bookkeeping for a delivered message always completes, even if the token is cancelled meanwhile.
    /// </summary>
    public async Task<ReplayReport> ReplayAsync(
        ReplayPolicy policy,
        Func<IMessageEnvelope, CancellationToken, Task> target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(target);
        var candidates = await _store.ListAsync(policy.Filter with { Limit = null }, cancellationToken).ConfigureAwait(false);
        var replayed = new List<string>();
        var failed = new List<string>();
        var skipped = 0;

        foreach (var message in candidates.OrderBy(m => m.FirstSeen))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (replayed.Count + failed.Count >= policy.MaxMessages)
            {
                skipped++;
                continue;
            }

            if (message.ReplayCount >= policy.MaxReplaysPerMessage)
            {
                skipped++;
                continue;
            }

            if (policy.DryRun)
            {
                replayed.Add(message.MessageId);
                continue;
            }

            var leaseUntil = DateTimeOffset.UtcNow + ReplayLease;
            if (!await _store.TryClaimForReplayAsync(message.MessageId, message.Source, leaseUntil, cancellationToken).ConfigureAwait(false))
            {
                // Another replayer holds the message, or it was already delivered and removed.
                skipped++;
                continue;
            }

            try
            {
                try
                {
                    await target(message.ToEnvelope(), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
#pragma warning disable CA1031 // A failing target must not abort the whole replay run.
                catch (Exception)
#pragma warning restore CA1031
                {
                    await _store.MarkReplayedAsync(message.MessageId, message.Source, CancellationToken.None).ConfigureAwait(false);
                    _metrics?.RecordReplayed(message.Fingerprint, false);
                    failed.Add(message.MessageId);
                    continue;
                }

                // The target returned normally, which a decorated consumer does even when it re-quarantined the message.
                var current = await _store.GetAsync(message.MessageId, message.Source, CancellationToken.None).ConfigureAwait(false);
                if (current is not null && (current.LastSeen != message.LastSeen || current.Attempts != message.Attempts))
                {
                    await _store.MarkReplayedAsync(message.MessageId, message.Source, CancellationToken.None).ConfigureAwait(false);
                    _metrics?.RecordReplayed(message.Fingerprint, false);
                    failed.Add(message.MessageId);
                    continue;
                }

                if (current is not null && policy.RemoveOnSuccess)
                {
                    await _store.RemoveAsync(message.MessageId, message.Source, CancellationToken.None).ConfigureAwait(false);
                }
                else if (current is not null)
                {
                    await _store.MarkReplayedAsync(message.MessageId, message.Source, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                // Released even on cancellation so the message is not held until the lease expires.
                await _store.ReleaseReplayClaimAsync(message.MessageId, message.Source, leaseUntil, CancellationToken.None).ConfigureAwait(false);
            }

            _metrics?.RecordReplayed(message.Fingerprint, true);
            replayed.Add(message.MessageId);
        }

        return new ReplayReport(replayed.Count, failed.Count, skipped, replayed, failed);
    }
}
