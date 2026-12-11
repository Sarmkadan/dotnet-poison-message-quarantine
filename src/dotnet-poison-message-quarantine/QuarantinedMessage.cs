namespace PoisonMessageQuarantine;

/// <summary>One entry of a captured exception chain.</summary>
public sealed record ExceptionInfo(string Type, string Message, string TopFrame, string? StackTrace)
{
    private const string TruncatedChainType = "PoisonMessageQuarantine.TruncatedChain";
    private const string TruncatedSuffix = " ...[truncated]";

    /// <summary>Captures the chain of an exception, outermost first, bounded by <see cref="ExceptionCaptureLimits.Default"/>.</summary>
    public static IReadOnlyList<ExceptionInfo> Capture(Exception exception) => Capture(exception, ExceptionCaptureLimits.Default);

    /// <summary>
    /// Captures the chain of an exception, outermost first, bounded by <paramref name="limits"/>. When the chain is
    /// longer than <see cref="ExceptionCaptureLimits.MaxExceptions"/>, a final <c>PoisonMessageQuarantine.TruncatedChain</c>
    /// entry reports how many exceptions were omitted.
    /// </summary>
    public static IReadOnlyList<ExceptionInfo> Capture(Exception exception, ExceptionCaptureLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return CaptureCore(exception, FingerprintOptions.Default, limits);
    }

    /// <summary>
    /// Captures the full chain of an exception, outermost first. <see cref="ExceptionInfo.TopFrame"/> holds the frames
    /// selected by <paramref name="options"/>, so pass the same options used for <see cref="ExceptionFingerprint.Compute(Exception, FingerprintOptions)"/>.
    /// The chain is bounded by <see cref="ExceptionCaptureLimits.Default"/>.
    /// </summary>
    public static IReadOnlyList<ExceptionInfo> Capture(Exception exception, FingerprintOptions options) =>
        CaptureCore(exception, options, ExceptionCaptureLimits.Default);

    private static List<ExceptionInfo> CaptureCore(Exception exception, FingerprintOptions options, ExceptionCaptureLimits limits)
    {
        ArgumentNullException.ThrowIfNull(options);
        var chain = new List<ExceptionInfo>();
        using var flattened = ExceptionFingerprint.Flatten(exception).GetEnumerator();
        while (chain.Count < limits.MaxExceptions && flattened.MoveNext())
        {
            var ex = flattened.Current;
            chain.Add(new ExceptionInfo(
                ex.GetType().FullName ?? ex.GetType().Name,
                Truncate(ex.Message, limits.MaxMessageLength),
                ExceptionFingerprint.TopFrame(ex, options),
                ex.StackTrace is { } stackTrace ? Truncate(stackTrace, limits.MaxStackTraceLength) : null));
        }

        var omitted = 0;
        while (flattened.MoveNext())
        {
            omitted++;
        }

        if (omitted > 0)
        {
            chain.Add(new ExceptionInfo(TruncatedChainType, $"{omitted} more exception(s) omitted", string.Empty, null));
        }

        return chain;
    }

    /// <summary>Cuts <paramref name="text"/> to <paramref name="maxLength"/> characters, never splitting a surrogate pair.</summary>
    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var cut = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..cut] + TruncatedSuffix;
    }
}

/// <summary>Bounds applied when capturing an exception chain into <see cref="ExceptionInfo"/> entries.</summary>
public sealed record ExceptionCaptureLimits
{
    /// <summary>Gets the default limits, applied by <see cref="ExceptionInfo.Capture(Exception)"/>.</summary>
    public static ExceptionCaptureLimits Default { get; } = new();

    /// <summary>
    /// Gets the maximum number of exceptions captured from the chain, not counting the truncation marker. Must be at least 1.
    /// </summary>
    public int MaxExceptions
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(MaxExceptions));
            field = value;
        }
    } = 32;

    /// <summary>
    /// Gets the maximum length, in UTF-16 code units, of a captured exception message before it is cut and suffixed
    /// with <c> ...[truncated]</c>. Must be at least 1.
    /// </summary>
    public int MaxMessageLength
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(MaxMessageLength));
            field = value;
        }
    } = 4096;

    /// <summary>
    /// Gets the maximum length, in UTF-16 code units, of a captured stack trace before it is cut and suffixed
    /// with <c> ...[truncated]</c>. Must be at least 1.
    /// </summary>
    public int MaxStackTraceLength
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(MaxStackTraceLength));
            field = value;
        }
    } = 16384;
}

/// <summary>A message held in quarantine together with its failure history.</summary>
public sealed record QuarantinedMessage
{
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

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

    /// <summary>Gets the payload decoded as UTF-8, without a leading byte order mark.</summary>
    public string PayloadText
    {
        get
        {
            ReadOnlySpan<byte> body = Payload;
            return System.Text.Encoding.UTF8.GetString(body.StartsWith(Utf8Bom) ? body[Utf8Bom.Length..] : body);
        }
    }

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
