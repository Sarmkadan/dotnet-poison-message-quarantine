using PoisonMessageQuarantine.Cli;

namespace PoisonMessageQuarantine.Tests;

public class CommandLineArgsFuzzTests
{
    private const int SeedCount = 20;
    private const int ParseIterations = 500;
    private const int FilterIterations = 500;
    private const int RoundTripCount = 200;

    private static readonly string[] TokenAlphabet =
    [
        "list", "show", "diff", "replay", "purge",
        "--db", "--filter", "--limit", "--dry-run", "--keep", "--messages",
        "--", "--=", "--=x", "--a=b=c", "-h", "", " ", "=",
        new string('q', 10_000),
        "--é", "日本語", "naïve", "a\uD800b", "\uDC00",
    ];

    private static readonly string FilterAlphabet = "abcXYZ019 =,é日\uD800";

    private static readonly string ValueAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._/:=é日 ";

    private static CommandLineArgs ParseLimit(string value) => CommandLineArgs.Parse(["list", "--limit", value]);

    [Fact]
    public void Parse_RandomTokenSequences_OnlyThrowCliException()
    {
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            var random = new Random(seed);
            for (var iteration = 0; iteration < ParseIterations; iteration++)
            {
                var args = new string[random.Next(0, 9)];
                for (var i = 0; i < args.Length; i++)
                {
                    args[i] = TokenAlphabet[random.Next(TokenAlphabet.Length)];
                }

                CommandLineArgs? parsed = null;
                var ex = Record.Exception(() => parsed = CommandLineArgs.Parse(args));

                Assert.True(ex is null or CliException,
                    $"seed {seed}, iteration {iteration}: Parse threw {ex?.GetType().FullName}");
                if (parsed is not null)
                {
                    Assert.Equal(args[0], parsed.Command);
                }
            }
        }
    }

    [Fact]
    public void Parse_EqualsForm_SplitsAtFirstEquals()
    {
        var parsed = CommandLineArgs.Parse(["list", "--filter=source=orders"]);

        Assert.Equal("source=orders", parsed.Get("--filter"));
    }

    [Fact]
    public void Parse_RepeatedOption_LastWins()
    {
        var parsed = CommandLineArgs.Parse(["list", "--limit", "5", "--limit", "7"]);

        Assert.Equal("7", parsed.Get("--limit"));
        Assert.Equal(7, parsed.GetInt("--limit"));
    }

    [Fact]
    public void Parse_OptionAtEnd_ThrowsRequiresValue()
    {
        var ex = Assert.Throws<CliException>(() => CommandLineArgs.Parse(["list", "--limit"]));

        Assert.Equal("option --limit requires a value", ex.Message);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("2147483647", int.MaxValue)]
    public void GetInt_Boundaries(string text, int expected)
    {
        Assert.Equal((int?)expected, ParseLimit(text).GetInt("--limit"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("2147483648")]
    [InlineData("1.0")]
    [InlineData("1e3")]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("٣")]
    public void GetInt_InvalidValues_ThrowCliException(string text)
    {
        var parsed = ParseLimit(text);

        Assert.Throws<CliException>(() => parsed.GetInt("--limit"));
    }

    [Fact]
    public void ParseFilter_RandomText_OnlyThrowsCliException()
    {
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            var random = new Random(seed);
            for (var iteration = 0; iteration < FilterIterations; iteration++)
            {
                var text = new char[random.Next(0, 41)];
                for (var i = 0; i < text.Length; i++)
                {
                    text[i] = FilterAlphabet[random.Next(FilterAlphabet.Length)];
                }

                var input = new string(text);
                var ex = Record.Exception(() => CommandLineArgs.ParseFilter(input));

                Assert.True(ex is null or CliException,
                    $"seed {seed}, iteration {iteration}: ParseFilter threw {ex?.GetType().FullName}");
            }
        }
    }

    [Fact]
    public void ParseFilter_RoundTrip()
    {
        var random = new Random(1);
        for (var i = 0; i < RoundTripCount; i++)
        {
            var fingerprint = RandomValue(random);
            var source = RandomValue(random);
            var type = RandomValue(random);

            var filter = CommandLineArgs.ParseFilter($"fingerprint={fingerprint}, source={source}, type={type}");

            Assert.Equal(fingerprint, filter.Fingerprint);
            Assert.Equal(source, filter.Source);
            Assert.Equal(type, filter.ExceptionType);
            Assert.Null(filter.MessageId);
            Assert.Null(filter.Kind);
        }
    }

    [Fact]
    public void ParseFilter_Aliases_MapToSameFields()
    {
        var filter = CommandLineArgs.ParseFilter("fp=abc123,exception=System.IO.IOException");

        Assert.Equal("abc123", filter.Fingerprint);
        Assert.Equal("System.IO.IOException", filter.ExceptionType);
    }

    [Fact]
    public void ParseFilter_KindIsCaseInsensitive()
    {
        var filter = CommandLineArgs.ParseFilter("KIND=poison");

        Assert.Equal(FailureKind.Poison, filter.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void ParseFilter_EmptyOrWhitespace_ReturnsAll(string? text)
    {
        Assert.Equal(QuarantineFilter.All, CommandLineArgs.ParseFilter(text));
    }

    private static string RandomValue(Random random)
    {
        while (true)
        {
            var chars = new char[random.Next(1, 13)];
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = ValueAlphabet[random.Next(ValueAlphabet.Length)];
            }

            var value = new string(chars);
            if (value[0] != '=' && value == value.Trim())
            {
                return value;
            }
        }
    }
}
