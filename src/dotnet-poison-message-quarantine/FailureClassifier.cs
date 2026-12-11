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
    private readonly object _rulesLock = new();

    // Copy-on-write: writers replace the array under _rulesLock, readers take one snapshot per call.
    private volatile (Func<Exception, bool> Match, FailureKind Kind)[] _rules = [];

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

    /// <summary>
    /// Gets or sets a callback that receives the exception thrown by a rule predicate. The throwing rule is treated as
    /// not matching and classification continues with the next rule. Exceptions thrown by the callback are ignored.
    /// Set it before classification starts; the callback may run on any thread that calls <see cref="Classify"/>.
    /// </summary>
    public Action<Exception>? PredicateFailed { get; set; }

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
        AddRule((ex => ex is TException typed && (predicate is null || predicate(typed)), kind));
        return this;
    }

    /// <summary>Adds a rule using an arbitrary predicate.</summary>
    public FailureClassifier When(Func<Exception, bool> predicate, FailureKind kind)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        AddRule((predicate, kind));
        return this;
    }

    private void AddRule((Func<Exception, bool> Match, FailureKind Kind) rule)
    {
        lock (_rulesLock)
        {
            _rules = [.. _rules, rule];
        }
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
        var rules = _rules;
        foreach (var ex in ExceptionFingerprint.Flatten(exception))
        {
            foreach (var (match, kind) in rules)
            {
                if (IsMatch(match, ex))
                {
                    return kind;
                }
            }
        }

        return null;
    }

    private bool IsMatch(Func<Exception, bool> match, Exception ex)
    {
        try
        {
            return match(ex);
        }
#pragma warning disable CA1031 // A user predicate must not abort classification; a throwing predicate counts as no match.
        catch (Exception predicateFailure)
#pragma warning restore CA1031
        {
            NotifyPredicateFailed(predicateFailure);
            return false;
        }
    }

    private void NotifyPredicateFailed(Exception predicateFailure)
    {
        var callback = PredicateFailed;
        if (callback is null)
        {
            return;
        }

        try
        {
            callback(predicateFailure);
        }
#pragma warning disable CA1031 // A diagnostics callback must not break classification.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
