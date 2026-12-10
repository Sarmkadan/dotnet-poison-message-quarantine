namespace PoisonMessageQuarantine.Tests;

public class ExceptionFingerprintTests
{
    private static Exception Thrown(Func<Exception> factory)
    {
        try
        {
            throw factory();
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Fact]
    public void Compute_SameCauseDifferentIds_ProducesSameFingerprint()
    {
        var a = Thrown(() => new KeyNotFoundException($"Order 1234 for customer {Guid.NewGuid()} not found"));
        var b = Thrown(() => new KeyNotFoundException($"Order 98 for customer {Guid.NewGuid()} not found"));
        Assert.Equal(ExceptionFingerprint.Compute(a), ExceptionFingerprint.Compute(b));
    }

    [Fact]
    public void Compute_DifferentExceptionTypes_ProduceDifferentFingerprints()
    {
        var a = Thrown(() => new FormatException("x"));
        var b = Thrown(() => new InvalidOperationException("x"));
        Assert.NotEqual(ExceptionFingerprint.Compute(a), ExceptionFingerprint.Compute(b));
    }

    [Fact]
    public void Compute_InnerExceptionChangesFingerprint()
    {
        var a = new InvalidOperationException("wrap", new FormatException("a"));
        var b = new InvalidOperationException("wrap", new TimeoutException("a"));
        Assert.NotEqual(ExceptionFingerprint.Compute(a), ExceptionFingerprint.Compute(b));
    }

    [Fact]
    public void Compute_CapturedChain_MatchesLiveException()
    {
        var ex = Thrown(() => new InvalidOperationException("wrap 5", new FormatException("value 'abc' bad")));
        Assert.Equal(ExceptionFingerprint.Compute(ex), ExceptionFingerprint.Compute(ExceptionInfo.Capture(ex)));
    }

    [Theory]
    [InlineData("Timeout after 3000 ms", "Timeout after <n> ms")]
    [InlineData("Field 'customerId' invalid", "Field '<value>' invalid")]
    [InlineData("Pointer 0xDEADBEEF", "Pointer <hex>")]
    [InlineData("Id 3f2504e0-4f89-11d3-9a0c-0305e82c3301 missing", "Id <guid> missing")]
    public void NormalizeMessage_ReplacesVolatileTokens(string input, string expected)
    {
        Assert.Equal(expected, ExceptionFingerprint.NormalizeMessage(input));
    }

    [Fact]
    public void Flatten_ReturnsOutermostFirst()
    {
        var ex = new InvalidOperationException("a", new ArgumentException("b", new FormatException("c")));
        var types = ExceptionFingerprint.Flatten(ex).Select(e => e.GetType()).ToArray();
        Assert.Equal([typeof(InvalidOperationException), typeof(ArgumentException), typeof(FormatException)], types);
    }
}
