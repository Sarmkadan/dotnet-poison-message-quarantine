namespace PoisonMessageQuarantine;

/// <summary>One entry of a captured exception chain.</summary>
public sealed record ExceptionInfo(string Type, string Message, string TopFrame, string? StackTrace)
{
    /// <summary>Captures the full chain of an exception, outermost first, using <see cref="FingerprintOptions.Default"/>.</summary>
    public static IReadOnlyList<ExceptionInfo> Capture(Exception exception) => Capture(exception, FingerprintOptions.Default);

    /// <summary>
    /// Captures the full chain of an exception, outermost first. <see cref="ExceptionInfo.TopFrame"/> holds the frames
    /// selected by <paramref name="options"/>, so pass the same options used for <see cref="ExceptionFingerprint.Compute(Exception, FingerprintOptions)"/>.
    /// </summary>
    public static IReadOnlyList<ExceptionInfo> Capture(Exception exception, FingerprintOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ExceptionFingerprint.Flatten(exception)
            .Select(ex => new ExceptionInfo(
                ex.GetType().FullName ?? ex.GetType().Name,
                ex.Message,
                ExceptionFingerprint.TopFrame(ex, options),
                ex.StackTrace))
            .ToList();
    }
}

/// <summary>A message held in quarantine together with its failure history.</summary>
public sealed record QuarantinedMessage
{
    /// <summary>Gets the message identifier.</summary>
    public required string MessageId { get; init; }

    /// <summary>Gets the source queue or channel.</summary>
    public required string Source { get; init; }

    /// <summary>Gets the raw payload.</summary>
    public required byte[] Payload { get; init; }

    /// <summary>Gets the transport headers.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets the exception chain of the most recent failure.</summary>
    public required IReadOnlyList<ExceptionInfo> ExceptionChain { get; init; }

    /// <summary>Gets the exception fingerprint used for grouping.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Gets the failure classification.</summary>
    public FailureKind Kind { get; init; }

    /// <summary>Gets the total attempts made so far.</summary>
    public int Attempts { get; init; }

    /// <summary>Gets when the message first failed.</summary>
    public DateTimeOffset FirstSeen { get; init; }

    /// <summary>Gets when the message last failed.</summary>
    public DateTimeOffset LastSeen { get; init; }

    /// <summary>Gets how many times the message has been replayed out of quarantine.</summary>
    public int ReplayCount { get; init; }

    /// <summary>Gets the payload decoded as UTF-8.</summary>
    public string PayloadText => System.Text.Encoding.UTF8.GetString(Payload);

    /// <summary>Converts the quarantined message back into an envelope for replay.</summary>
    public MessageEnvelope ToEnvelope()
    {
        var headers = new Dictionary<string, string>(Headers)
        {
            ["x-quarantine-fingerprint"] = Fingerprint,
            ["x-quarantine-replay"] = (ReplayCount + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        return new MessageEnvelope(MessageId, Source, Payload, headers, 1);
    }
}
