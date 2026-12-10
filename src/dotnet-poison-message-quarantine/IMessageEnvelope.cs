namespace PoisonMessageQuarantine;

/// <summary>
/// A transport-neutral view of a message received from a queue or stream.
/// </summary>
public interface IMessageEnvelope
{
    /// <summary>Gets the stable message identifier used to correlate redeliveries.</summary>
    string MessageId { get; }

    /// <summary>Gets the logical source (queue, topic, channel name).</summary>
    string Source { get; }

    /// <summary>Gets the raw payload bytes.</summary>
    ReadOnlyMemory<byte> Payload { get; }

    /// <summary>Gets transport headers.</summary>
    IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>Gets the delivery attempt reported by the transport (1 for first delivery).</summary>
    int DeliveryAttempt { get; }
}

/// <summary>
/// Default immutable implementation of <see cref="IMessageEnvelope"/>.
/// </summary>
public sealed record MessageEnvelope(
    string MessageId,
    string Source,
    ReadOnlyMemory<byte> Payload,
    IReadOnlyDictionary<string, string> Headers,
    int DeliveryAttempt = 1) : IMessageEnvelope
{
    /// <summary>Creates an envelope from a UTF-8 string payload.</summary>
    public static MessageEnvelope FromText(string messageId, string source, string payload, IReadOnlyDictionary<string, string>? headers = null, int deliveryAttempt = 1)
    {
        return new MessageEnvelope(
            messageId,
            source,
            System.Text.Encoding.UTF8.GetBytes(payload),
            headers ?? new Dictionary<string, string>(),
            deliveryAttempt);
    }
}
