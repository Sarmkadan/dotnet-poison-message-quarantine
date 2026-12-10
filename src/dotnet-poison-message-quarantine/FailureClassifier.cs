namespace PoisonMessageQuarantine;

/// <summary>How a failed message should be treated.</summary>
public enum FailureKind
{
    /// <summary>Failure is expected to go away on retry (timeouts, throttling).</summary>
    Transient,

    /// <summary>Failure will never succeed for this message (validation, deserialization).</summary>
    Permanent,

    /// <summary>A message that keeps failing beyond the attempt budget.</summary>
    Poison,
}

/// <summary>
/// Classifies failures into <see cref="FailureKind"/> using ordered exception rules and an attempt budget.
/// </summary>
public sealed class FailureClassifier
{
    private readonly List<(Func<Exception, bool> Match, FailureKind Kind)> _rules = [];

    /// <summary>Creates a classifier with the given attempt budget.</summary>
    public FailureClassifier(int maxAttempts = 5)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        MaxAttempts = maxAttempts;
    }

    /// <summary>Gets the number of attempts after which a transient failure becomes poison.</summary>
    public int MaxAttempts { get; }

    /// <summary>Gets or sets the kind used when no rule matches.</summary>
    public FailureKind DefaultKind { get; set; } = FailureKind.Transient;

    /// <summary>Creates a classifier with sensible defaults for common .NET exceptions.</summary>
    public static FailureClassifier CreateDefault(int maxAttempts = 5)
    {
        return new FailureClassifier(maxAttempts)
            .On<TimeoutException>(FailureKind.Transient)
            .On<OperationCanceledException>(FailureKind.Transient)
            .On<System.Text.Json.JsonException>(FailureKind.Permanent)
            .On<FormatException>(FailureKind.Permanent)
            .On<ArgumentException>(FailureKind.Permanent)
            .On<InvalidCastException>(FailureKind.Permanent)
            .On<NotSupportedException>(FailureKind.Permanent);
    }

    /// <summary>Adds a rule matching exceptions of type <typeparamref name="TException"/> (including derived types).</summary>
    public FailureClassifier On<TException>(FailureKind kind, Func<TException, bool>? predicate = null)
        where TException : Exception
    {
        _rules.Add((ex => ex is TException typed && (predicate is null || predicate(typed)), kind));
        return this;
    }

    /// <summary>Adds a rule using an arbitrary predicate.</summary>
    public FailureClassifier When(Func<Exception, bool> predicate, FailureKind kind)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _rules.Add((predicate, kind));
        return this;
    }

    /// <summary>
    /// Classifies an exception given the attempt number that produced it. The whole exception chain
    /// (inner and aggregate exceptions) is inspected; the first matching rule wins, outermost exception first.
    /// </summary>
    public FailureKind Classify(Exception exception, int attempt)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var kind = MatchRules(exception) ?? DefaultKind;
        if (kind == FailureKind.Transient && attempt >= MaxAttempts)
        {
            return FailureKind.Poison;
        }

        return kind;
    }

    private FailureKind? MatchRules(Exception exception)
    {
        foreach (var ex in ExceptionFingerprint.Flatten(exception))
        {
            foreach (var (match, kind) in _rules)
            {
                if (match(ex))
                {
                    return kind;
                }
            }
        }

        return null;
    }
}
