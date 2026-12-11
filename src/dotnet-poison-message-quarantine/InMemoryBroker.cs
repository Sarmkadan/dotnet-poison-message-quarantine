using System.Collections.Concurrent;

namespace PoisonMessageQuarantine;

/// <summary>
/// A minimal in-memory broker with named queues, acknowledgements and redelivery counting.
/// Intended for tests and local experiments of consumer behavior.
/// </summary>
public sealed class InMemoryBroker
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<MessageEnvelope>> _queues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Queue, string Id), MessageEnvelope> _inFlight = new();

    /// <summary>Publishes a message to a queue. The envelope's source is set to the queue name.</summary>
    public void Publish(string queue, IMessageEnvelope envelope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentNullException.ThrowIfNull(envelope);
        var copy = new MessageEnvelope(envelope.MessageId, queue, envelope.Payload, envelope.Headers, Math.Max(1, envelope.DeliveryAttempt));
        GetQueue(queue).Enqueue(copy);
    }

    /// <summary>Gets the number of messages waiting (not in flight) in a queue.</summary>
    public int Count(string queue) => GetQueue(queue).Count;

    /// <summary>Gets the number of delivered but unacknowledged messages.</summary>
    public int InFlightCount => _inFlight.Count;

    /// <summary>Takes the next message; it stays in flight until acked or nacked.</summary>
    public bool TryReceive(string queue, out IMessageEnvelope? envelope)
    {
        if (GetQueue(queue).TryDequeue(out var message))
        {
            _inFlight[(queue, message.MessageId)] = message;
            envelope = message;
            return true;
        }

        envelope = null;
        return false;
    }

    /// <summary>Acknowledges and forgets an in-flight message.</summary>
    public bool Ack(string queue, string messageId) => _inFlight.TryRemove((queue, messageId), out _);

    /// <summary>Returns an in-flight message to its queue with the delivery attempt incremented.</summary>
    public bool Nack(string queue, string messageId) => Requeue(queue, messageId, incrementAttempt: true);

    private bool Requeue(string queue, string messageId, bool incrementAttempt)
    {
        if (!_inFlight.TryRemove((queue, messageId), out var message))
        {
            return false;
        }

        GetQueue(queue).Enqueue(incrementAttempt ? message with { DeliveryAttempt = message.DeliveryAttempt + 1 } : message);
        return true;
    }

    /// <summary>
    /// Drains a queue through a decorated handler: success and quarantine acknowledge, retry and store-failure
    /// nack (redelivering with a higher attempt). Stops when the queue is empty, so a store that keeps failing
    /// will keep the message cycling and the drain will not end.
    /// </summary>
    public async Task<ConsumerStats> DrainAsync(
        string queue,
        Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        int ok = 0, retried = 0, quarantined = 0, storeFailed = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReceive(queue, out var envelope))
            {
                break;
            }

            ConsumeResult result;
            try
            {
                result = await handler(envelope!, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Requeue(queue, envelope!.MessageId, incrementAttempt: false);
                throw;
            }
            catch
            {
                Requeue(queue, envelope!.MessageId, incrementAttempt: true);
                throw;
            }

            switch (result.Outcome)
            {
                case ConsumeOutcome.Retry:
                    retried++;
                    Nack(queue, envelope!.MessageId);
                    break;
                case ConsumeOutcome.StoreFailed:
                    storeFailed++;
                    Nack(queue, envelope!.MessageId);
                    break;
                case ConsumeOutcome.Quarantined:
                    quarantined++;
                    Ack(queue, envelope!.MessageId);
                    break;
                default:
                    ok++;
                    Ack(queue, envelope!.MessageId);
                    break;
            }
        }

        return new ConsumerStats(ok, retried, quarantined, storeFailed);
    }

    private ConcurrentQueue<MessageEnvelope> GetQueue(string queue) => _queues.GetOrAdd(queue, _ => new ConcurrentQueue<MessageEnvelope>());
}
