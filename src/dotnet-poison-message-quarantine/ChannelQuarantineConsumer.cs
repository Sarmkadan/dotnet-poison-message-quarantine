using System.Threading.Channels;

namespace PoisonMessageQuarantine;

/// <summary>Counters from a consumer run.</summary>
public sealed record ConsumerStats(int Succeeded, int Retried, int Quarantined);

/// <summary>
/// Adapter that drives a quarantine-decorated handler from a <see cref="ChannelReader{T}"/>.
/// </summary>
public static class ChannelQuarantineConsumer
{
    /// <summary>
    /// Reads until the channel completes or cancellation is requested. Messages with outcome
    /// <see cref="ConsumeOutcome.Retry"/> are written to <paramref name="retryWriter"/> with an incremented
    /// delivery attempt when one is supplied; otherwise they are counted and dropped.
    /// </summary>
    public static async Task<ConsumerStats> RunAsync(
        ChannelReader<IMessageEnvelope> reader,
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler,
        ChannelWriter<IMessageEnvelope>? retryWriter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(handler);
        int ok = 0, retried = 0, quarantined = 0;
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
                    if (retryWriter is not null)
                    {
                        var next = new MessageEnvelope(envelope.MessageId, envelope.Source, envelope.Payload, envelope.Headers, result.Attempts + 1);
                        await retryWriter.WriteAsync(next, cancellationToken).ConfigureAwait(false);
                    }

                    break;
            }
        }

        return new ConsumerStats(ok, retried, quarantined);
    }
}
