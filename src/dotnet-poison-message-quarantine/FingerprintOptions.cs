namespace PoisonMessageQuarantine;

/// <summary>Controls which stack frames <see cref="ExceptionFingerprint"/> includes.</summary>
public sealed class FingerprintOptions
{
    /// <summary>Gets the options used when none are supplied: one frame, the first user frame.</summary>
    public static FingerprintOptions Default { get; } = new();

    /// <summary>
    /// Gets the number of frames, starting at the first non-framework frame, that feed the fingerprint.
    /// Must be at least 1; when the stack holds fewer frames, only the available ones are used.
    /// </summary>
    public int FrameDepth { get; init; } = 1;
}
