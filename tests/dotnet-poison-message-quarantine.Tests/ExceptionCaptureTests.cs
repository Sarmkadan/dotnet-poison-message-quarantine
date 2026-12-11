using System.Text.Json;

namespace PoisonMessageQuarantine.Tests;

public class ExceptionCaptureTests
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

    private static AggregateException HugeAggregate(int count)
    {
        var inner = Enumerable.Range(0, count).Select(i => (Exception)new FormatException($"bad item {i}"));
        return new AggregateException("batch failed", inner);
    }

    [Fact]
    public void Capture_SmallChain_IsUnchanged()
    {
        var ex = Thrown(() => new InvalidOperationException("outer failure", new FormatException("inner failure")));

        var chain = ExceptionInfo.Capture(ex);

        Assert.Equal(2, chain.Count);
        Assert.Equal(typeof(InvalidOperationException).FullName, chain[0].Type);
        Assert.Equal("outer failure", chain[0].Message);
        Assert.Equal(typeof(FormatException).FullName, chain[1].Type);
        Assert.Equal("inner failure", chain[1].Message);
        Assert.Equal(ex.StackTrace, chain[0].StackTrace);
    }

    [Fact]
    public void Capture_HugeAggregate_IsCappedWithMarker()
    {
        var chain = ExceptionInfo.Capture(HugeAggregate(10_000));

        Assert.Equal(33, chain.Count);
        Assert.Equal(typeof(AggregateException).FullName, chain[0].Type);
        var marker = chain[^1];
        Assert.Equal("PoisonMessageQuarantine.TruncatedChain", marker.Type);
        Assert.Equal("9969 more exception(s) omitted", marker.Message);
        Assert.Equal(string.Empty, marker.TopFrame);
        Assert.Null(marker.StackTrace);
    }

    [Fact]
    public void Capture_LongMessage_IsTruncated()
    {
        var ex = new InvalidOperationException(new string('x', 100_000));

        var info = ExceptionInfo.Capture(ex)[0];

        Assert.True(info.Message.Length <= 4096 + 16);
        Assert.EndsWith(" ...[truncated]", info.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Capture_LongMessageEndingInHighSurrogate_DoesNotSplitPair()
    {
        var limits = new ExceptionCaptureLimits { MaxMessageLength = 5 };
        var ex = new InvalidOperationException("abcd\U0001F600efgh");

        var info = ExceptionInfo.Capture(ex, limits)[0];

        Assert.Equal("abcd ...[truncated]", info.Message);
    }

    [Fact]
    public void Capture_CustomLimits_AreApplied()
    {
        var limits = new ExceptionCaptureLimits { MaxExceptions = 2, MaxStackTraceLength = 50 };
        var ex = Thrown(() => new InvalidOperationException("outer", new FormatException("middle", new TimeoutException("inner"))));

        var chain = ExceptionInfo.Capture(ex, limits);

        Assert.Equal(3, chain.Count);
        Assert.Equal("1 more exception(s) omitted", chain[2].Message);
        Assert.Equal("PoisonMessageQuarantine.TruncatedChain", chain[2].Type);
        Assert.NotNull(chain[0].StackTrace);
        Assert.True(chain[0].StackTrace!.Length <= 50 + " ...[truncated]".Length);
        Assert.EndsWith(" ...[truncated]", chain[0].StackTrace, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Limits_Invalid_Throw(int value)
    {
        var ex = new InvalidOperationException("x");

        Assert.Throws<ArgumentOutOfRangeException>(() => new ExceptionCaptureLimits { MaxExceptions = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExceptionCaptureLimits { MaxMessageLength = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExceptionCaptureLimits { MaxStackTraceLength = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => ExceptionInfo.Capture(ex, new ExceptionCaptureLimits { MaxExceptions = value }));
    }

    [Fact]
    public void Capture_SerializedSize_IsBounded()
    {
        var chain = ExceptionInfo.Capture(HugeAggregate(10_000));

        var json = JsonSerializer.Serialize(chain);

        Assert.True(json.Length < 1_000_000, $"Serialized chain is {json.Length} characters.");
    }
}
