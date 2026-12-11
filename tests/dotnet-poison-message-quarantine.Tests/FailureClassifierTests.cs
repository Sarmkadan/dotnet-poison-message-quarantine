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

    [Fact]
    public void Classify_ThrowingPredicate_IsSkippedAndNextRuleApplies()
    {
        var failures = new List<Exception>();
        var c = new FailureClassifier(5)
            .When(_ => throw new InvalidOperationException("boom"), FailureKind.Permanent)
            .On<TimeoutException>(FailureKind.Transient);
        c.PredicateFailed = failures.Add;

        Assert.Equal(FailureKind.Transient, c.Classify(new TimeoutException(), 1));
        Assert.IsType<InvalidOperationException>(Assert.Single(failures));
    }

    [Fact]
    public void Classify_ThrowingPredicate_NoOtherRule_UsesDefaultKind()
    {
        var c = new FailureClassifier(5)
        {
            DefaultKind = FailureKind.Permanent,
        };
        c.When(_ => throw new InvalidOperationException("boom"), FailureKind.Transient);

        Assert.Equal(FailureKind.Permanent, c.Classify(new TimeoutException(), 1));
    }

    [Fact]
    public void Classify_ThrowingPredicateFailedCallback_DoesNotEscape()
    {
        var c = new FailureClassifier(5)
            .When(_ => throw new InvalidOperationException("boom"), FailureKind.Permanent)
            .On<TimeoutException>(FailureKind.Transient);
        c.PredicateFailed = _ => throw new InvalidOperationException("callback");

        Assert.Equal(FailureKind.Transient, c.Classify(new TimeoutException(), 1));
    }

    [Fact]
    public async Task Classify_ConcurrentWithRuleRegistration_DoesNotThrow()
    {
        var c = FailureClassifier.CreateDefault();

        var classifyTasks = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() =>
            {
                var mismatches = 0;
                for (var i = 0; i < 20_000; i++)
                {
                    if (c.Classify(new FormatException(), 1) != FailureKind.Permanent)
                    {
                        mismatches++;
                    }
                }

                return mismatches;
            }))
            .ToArray();
        var registerTask = Task.Run(() =>
        {
            for (var i = 0; i < 2_000; i++)
            {
                c.On<InvalidCastException>(FailureKind.Transient);
            }
        });

        await registerTask;
        var mismatches = await Task.WhenAll(classifyTasks);
        Assert.All(mismatches, count => Assert.Equal(0, count));
    }

    [Fact]
    public void On_AfterClassify_NewRuleIsVisible()
    {
        var c = new FailureClassifier(5);
        Assert.Equal(FailureKind.Transient, c.Classify(new IOException(), 1));

        c.On<IOException>(FailureKind.Permanent);

        Assert.Equal(FailureKind.Permanent, c.Classify(new IOException(), 1));
    }

    [Fact]
    public void Classify_BudgetOfOne_FirstTransientFailureIsPoison()
    {
        var c = FailureClassifier.CreateDefault(1);
        Assert.Equal(FailureKind.Poison, c.Classify(new TimeoutException(), 1));
    }

    [Fact]
    public void Classify_TransientBecomesPoisonExactlyAtBudget_ForAllBudgetsAndAttempts()
    {
        for (var max = 1; max <= 6; max++)
        {
            var c = FailureClassifier.CreateDefault(max);
            for (var attempt = 1; attempt <= 8; attempt++)
            {
                var expected = attempt >= max ? FailureKind.Poison : FailureKind.Transient;
                Assert.Equal(expected, c.Classify(new TimeoutException(), attempt));
            }
        }
    }

    [Fact]
    public void Classify_AttemptAboveBudget_StaysPoisonAndDoesNotChangeKind()
    {
        var c = FailureClassifier.CreateDefault(3);
        Assert.Equal(FailureKind.Poison, c.Classify(new TimeoutException(), 7));
        Assert.Equal(FailureKind.Permanent, c.Classify(new FormatException(), 7));
    }

    [Fact]
    public void Classify_DefaultKindPermanentWithNoRules_IsPermanentAtAnyAttempt()
    {
        var c = new FailureClassifier(3) { DefaultKind = FailureKind.Permanent };
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            Assert.Equal(FailureKind.Permanent, c.Classify(new TimeoutException(), attempt));
        }
    }
}
