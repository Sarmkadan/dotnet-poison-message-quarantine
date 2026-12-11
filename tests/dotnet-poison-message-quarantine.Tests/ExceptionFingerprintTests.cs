using System.Globalization;
using System.Runtime.CompilerServices;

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

    [Fact]
    public void Compute_AggregateInnerOrder_DoesNotMatter()
    {
        var timeout = Thrown(() => new TimeoutException("t 1"));
        var format = Thrown(() => new FormatException("bad"));
        var a = new AggregateException(timeout, format);
        var b = new AggregateException(format, timeout);
        Assert.Equal(ExceptionFingerprint.Compute(a), ExceptionFingerprint.Compute(b));
    }

    [Fact]
    public void Compute_AggregateDuplicateInners_Collapse()
    {
        var three = new AggregateException(Enumerable.Range(0, 3).Select(_ => Thrown(() => new TimeoutException("t 1"))));
        var five = new AggregateException(Enumerable.Range(0, 5).Select(_ => Thrown(() => new TimeoutException("t 1"))));
        Assert.Equal(ExceptionFingerprint.Compute(three), ExceptionFingerprint.Compute(five));
    }

    [Fact]
    public void Compute_AggregateWithDifferentInnerTypes_Differ()
    {
        var timeout = Thrown(() => new TimeoutException("t 1"));
        var a = new AggregateException(timeout, Thrown(() => new FormatException("bad")));
        var b = new AggregateException(timeout, Thrown(() => new InvalidCastException("bad")));
        Assert.NotEqual(ExceptionFingerprint.Compute(a), ExceptionFingerprint.Compute(b));
    }

    [Fact]
    public void Compute_AggregateCapturedChain_MatchesLive()
    {
        var nested = new AggregateException(
            Thrown(() => new TimeoutException("t 1")),
            Thrown(() => new FormatException("bad")));
        var ex = Thrown(() => new AggregateException(nested, Thrown(() => new TimeoutException("t 2"))));
        Assert.Equal(ExceptionFingerprint.Compute(ex), ExceptionFingerprint.Compute(ExceptionInfo.Capture(ex)));
    }

    [Fact]
    public void Compute_NonAggregateChain_FingerprintIsPinned()
    {
        var chain = new[]
        {
            new ExceptionInfo("System.InvalidOperationException", "outer 1", "A.B", null),
            new ExceptionInfo("System.FormatException", "bad 'x'", "C.D", null),
        };
        Assert.Equal("42d1b4404729192e", ExceptionFingerprint.Compute(chain));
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

    [Theory]
    [InlineData("Can't parse 'abc', don't retry", "Can't parse '<value>', don't retry")]
    [InlineData("Customer O'Brien's order 17 failed", "Customer O'Brien's order <n> failed")]
    [InlineData("Field 'a' and 'b' invalid", "Field '<value>' and '<value>' invalid")]
    public void NormalizeMessage_Apostrophes(string input, string expected)
    {
        Assert.Equal(expected, ExceptionFingerprint.NormalizeMessage(input));
    }

    [Fact]
    public void NormalizeMessage_SameTemplateDifferentValues_AreEqual()
    {
        Assert.Equal(
            ExceptionFingerprint.NormalizeMessage("Can't parse 'abc'"),
            ExceptionFingerprint.NormalizeMessage("Can't parse 'xyz-42'"));
    }

    [Fact]
    public void NormalizeMessage_HugeMessage_IsBounded()
    {
        var builder = new System.Text.StringBuilder(5_000_000);
        while (builder.Length < 5_000_000)
        {
            builder.Append("x1 ");
        }

        builder.Length = 5_000_000;

        var result = ExceptionFingerprint.NormalizeMessage(builder.ToString());

        Assert.True(result.Length <= 2048 + 32, $"length {result.Length}");
        Assert.EndsWith("<truncated>", result, StringComparison.Ordinal);
    }

    [Fact]
    public void NormalizeMessage_Properties()
    {
        string[] alphabet =
        [
            "a", "Z", "q", "0", "7", "9", "'", "\"", "-", "0x", "{", "}", " ",
            "é", "Ж", "ß", "\U0001F600", "\U0001D538",
        ];
        var random = new Random(12345);

        for (var i = 0; i < 2000; i++)
        {
            var target = random.Next(0, 301);
            var builder = new System.Text.StringBuilder();
            while (builder.Length < target)
            {
                var token = alphabet[random.Next(alphabet.Length)];
                if (builder.Length + token.Length <= target)
                {
                    builder.Append(token);
                }
            }

            var input = builder.ToString();
            var once = ExceptionFingerprint.NormalizeMessage(input);

            Assert.Equal(once, ExceptionFingerprint.NormalizeMessage(once));
            Assert.False(once.Any(char.IsDigit), $"digit left in normalized input #{i}");
        }
    }

    [Fact]
    public void Flatten_ReturnsOutermostFirst()
    {
        var ex = new InvalidOperationException("a", new ArgumentException("b", new FormatException("c")));
        var types = ExceptionFingerprint.Flatten(ex).Select(e => e.GetType()).ToArray();
        Assert.Equal([typeof(InvalidOperationException), typeof(ArgumentException), typeof(FormatException)], types);
    }

    private static readonly string UserTypeName = typeof(ExceptionFingerprintTests).FullName!;

    private static async Task<Exception> ThrowFromAsyncLambdaAsync(string id)
    {
        Func<string, Task> handler = async key =>
        {
            await Task.Yield();
            throw new KeyNotFoundException($"Order {key} not found");
        };

        try
        {
            await handler(id);
        }
        catch (KeyNotFoundException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("handler did not throw");
    }

    private static FormatException ParseUserInput(string text)
    {
        try
        {
            _ = int.Parse(text, CultureInfo.InvariantCulture);
        }
        catch (FormatException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("parse succeeded");
    }

    [Fact]
    public async Task Compute_ThrowFromAsyncLambda_IsStableAndPointsToUserMethod()
    {
        var a = await ThrowFromAsyncLambdaAsync("1234");
        var b = await ThrowFromAsyncLambdaAsync("98");

        Assert.Equal(ExceptionFingerprint.Compute(a), ExceptionFingerprint.Compute(b));
        Assert.Equal($"{UserTypeName}.{nameof(ThrowFromAsyncLambdaAsync)}", ExceptionInfo.Capture(a)[0].TopFrame);
    }

    [Fact]
    public void Compute_ThrowInsideFrameworkCall_IsStableAndSkipsFrameworkFrames()
    {
        var a = ParseUserInput("abc");
        var b = ParseUserInput("xyz");

        Assert.Equal(ExceptionFingerprint.Compute(a), ExceptionFingerprint.Compute(b));
        Assert.Equal($"{UserTypeName}.{nameof(ParseUserInput)}", ExceptionInfo.Capture(a)[0].TopFrame);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ParseOrThrow(string text) => _ = int.Parse(text, CultureInfo.InvariantCulture);

    private static FormatException ParseOneLevelDeeper(string text)
    {
        try
        {
            ParseOrThrow(text);
        }
        catch (FormatException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("parse succeeded");
    }

    [Fact]
    public void Compute_FrameDepth_IncludesFramesFromFirstUserFrame()
    {
        var ex = ParseOneLevelDeeper("abc");
        var frames = ExceptionInfo.Capture(ex, new FingerprintOptions { FrameDepth = 2 })[0].TopFrame.Split(" -> ");

        Assert.Equal([$"{UserTypeName}.{nameof(ParseOrThrow)}", $"{UserTypeName}.{nameof(ParseOneLevelDeeper)}"], frames);
    }

    [Fact]
    public void Compute_FrameDepthBelowOne_Throws()
    {
        var ex = ParseUserInput("abc");
        Assert.Throws<ArgumentOutOfRangeException>(() => ExceptionFingerprint.Compute(ex, new FingerprintOptions { FrameDepth = 0 }));
    }
}
