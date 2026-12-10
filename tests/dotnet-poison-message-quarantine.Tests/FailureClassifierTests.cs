using System.Text.Json;

namespace PoisonMessageQuarantine.Tests;

public class FailureClassifierTests
{
    [Fact]
    public void Classify_TimeoutBelowBudget_IsTransient()
    {
        var c = FailureClassifier.CreateDefault(3);
        Assert.Equal(FailureKind.Transient, c.Classify(new TimeoutException(), 2));
    }

    [Fact]
    public void Classify_TransientAtBudget_BecomesPoison()
    {
        var c = FailureClassifier.CreateDefault(3);
        Assert.Equal(FailureKind.Poison, c.Classify(new TimeoutException(), 3));
    }

    [Fact]
    public void Classify_JsonException_IsPermanentOnFirstAttempt()
    {
        var c = FailureClassifier.CreateDefault();
        Assert.Equal(FailureKind.Permanent, c.Classify(new JsonException("bad"), 1));
    }

    [Fact]
    public void Classify_DerivedException_MatchesBaseRule()
    {
        var c = FailureClassifier.CreateDefault();
        Assert.Equal(FailureKind.Permanent, c.Classify(new ArgumentNullException("x"), 1));
    }

    [Fact]
    public void Classify_InnerExceptionMatches_WhenOuterIsUnknown()
    {
        var c = new FailureClassifier(5).On<FormatException>(FailureKind.Permanent);
        var ex = new InvalidOperationException("wrap", new FormatException("inner"));
        Assert.Equal(FailureKind.Permanent, c.Classify(ex, 1));
    }

    [Fact]
    public void Classify_AggregateException_InspectsAllInner()
    {
        var c = new FailureClassifier(5).On<FormatException>(FailureKind.Permanent);
        var ex = new AggregateException(new IOException("a"), new FormatException("b"));
        Assert.Equal(FailureKind.Permanent, c.Classify(ex, 1));
    }

    [Fact]
    public void Classify_PredicateRule_OnlyMatchesWhenTrue()
    {
        var c = new FailureClassifier(5)
            .On<InvalidOperationException>(FailureKind.Permanent, e => e.Message.Contains("schema", StringComparison.Ordinal));
        Assert.Equal(FailureKind.Permanent, c.Classify(new InvalidOperationException("schema v2"), 1));
        Assert.Equal(FailureKind.Transient, c.Classify(new InvalidOperationException("db busy"), 1));
    }

    [Fact]
    public void Classify_FirstRuleWins()
    {
        var c = new FailureClassifier(5)
            .When(e => e is IOException, FailureKind.Transient)
            .On<IOException>(FailureKind.Permanent);
        Assert.Equal(FailureKind.Transient, c.Classify(new IOException(), 1));
    }

    [Fact]
    public void Constructor_ZeroAttempts_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FailureClassifier(0));
    }
}
