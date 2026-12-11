using System.Threading.Channels;

namespace PoisonMessageQuarantine;

/// <summary>Counters from a consumer run. <c>StoreFailed</c> counts messages handed back after a quarantine store error.</summary>
public sealed record ConsumerStats(int Succeeded, int Retried, int Quarantined, int StoreFailed = 0);

/// <summary>
/// Adapter that drives a quarantine-decorated handler from a <see cref="ChannelReader{T}"/>.
/// </summary>
public static class ChannelQuarantineConsumer
{
    /// <summary>
    /// Reads until the channel completes or cancellation is requested. Messages with outcome
    /// <see cref="ConsumeOutcome.Retry"/> or <see cref="ConsumeOutcome.StoreFailed"/> are written to
    /// <paramref name="retryWriter"/> with an incremented delivery attempt when one is supplied; otherwise they are
    /// counted and dropped. If a bounded <paramref name="retryWriter"/> is full, the message is dropped instead of awaited
    /// (still counted as retried). A completed writer throws <see cref="ChannelClosedException"/>. A store failure never
    /// stops the loop; the remaining messages are still read.
    /// </summary>
    public static async Task<ConsumerStats> RunAsync(
        ChannelReader<IMessageEnvelope> reader,
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler,
        ChannelWriter<IMessageEnvelope>? retryWriter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(handler);
        int ok = 0, retried = 0, quarantined = 0, storeFailed = 0;
        await foreach (var envelope in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var result = await handler(envelope, cancellationToken).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case ConsumeOutcome.Succeeded:
                    ok++;
                    break;
                case ConsumeOutcome.Quarantined:
                    quarantined++;
                    break;
                case ConsumeOutcome.Retry:
                    retried++;
                    await RequeueAsync(envelope, result.Attempts, retryWriter, cancellationToken).ConfigureAwait(false);
                    break;
                case ConsumeOutcome.StoreFailed:
                    storeFailed++;
                    await RequeueAsync(envelope, result.Attempts, retryWriter, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }

        return new ConsumerStats(ok, retried, quarantined, storeFailed);
    }

    private static async Task RequeueAsync(IMessageEnvelope envelope, int attempts, ChannelWriter<IMessageEnvelope>? retryWriter, CancellationToken cancellationToken)
    {
        if (retryWriter is not null)
        {
            var next = new MessageEnvelope(envelope.MessageId, envelope.Source, envelope.Payload, envelope.Headers, attempts + 1);
            // A full bounded retry channel is shared with this single reader, so waiting for space would never complete.
            // The write is attempted, and if it is still pending (channel full) it is cancelled and the message is dropped.
            // A completed writer throws ChannelClosedException synchronously and is surfaced to the caller.
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var write = retryWriter.WriteAsync(next, probe.Token);
            if (!write.IsCompleted)
            {
                probe.Cancel();
            }

            try
            {
                await write.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (probe.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
            }
        }
    }
}
