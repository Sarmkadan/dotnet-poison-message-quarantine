using System.Diagnostics;
using System.Globalization;

namespace PoisonMessageQuarantine.Tests;

/// <summary>
/// Seeded pseudo-random invariants of <see cref="ExceptionFingerprint"/>. These assert relations between fingerprints
/// (agreement, invariance, sensitivity, shape) and never a specific normalized string, so they survive changes to the
/// normalization rules.
/// </summary>
public class FingerprintPropertyTests
{
    private const int Iterations = 200;
    private const int SeedLiveAndCaptured = 20_260_101;
    private const int SeedVolatileInvariance = 20_260_102;
    private const int SeedTypeSensitivity = 20_260_103;
    private const int SeedShape = 20_260_104;
    private const int SeedFlattenGraph = 20_260_105;

    private static readonly Func<string, Exception?, Exception>[] Factories =
    [
        (message, inner) => new InvalidOperationException(message, inner),
        (message, inner) => new FormatException(message, inner),
        (message, inner) => new TimeoutException(message, inner),
        (message, inner) => new ArgumentException(message, inner),
    ];

    private static readonly string[] Words =
        ["order", "customer", "failed", "timeout", "retry", "value", "bad", "item", "after", "ms", "field", "parse"];

    private static readonly bool[] ThrownModes = [false, true];

    private const string QuotedAlphabet = "abcdefXYZ0123456789 ";

    private enum PartKind
    {
        Word,
        Guid,
        Integer,
        Quoted,
    }

    private sealed record Part(PartKind Kind, string Text);

    /// <summary>A template node: a message template plus either one inner exception or an AggregateException's inners.</summary>
    private sealed record Node(int Type, bool Aggregate, IReadOnlyList<Part> Message, IReadOnlyList<Node> Children);

    private static void ForEachIteration(int seed, Action<int, Random> body)
    {
        var random = new Random(seed);
        for (var i = 0; i < Iterations; i++)
        {
            try
            {
                body(i, random);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"seed {seed}, iteration {i}: {ex.Message}", ex);
            }
        }
    }

    private static Node RandomNode(Random random, int depth)
    {
        var type = random.Next(Factories.Length);
        var message = RandomMessage(random);
        if (depth == 1)
        {
            return new Node(type, false, message, []);
        }

        if (random.Next(2) == 0)
        {
            return new Node(type, false, message, [RandomNode(random, depth - 1)]);
        }

        var count = random.Next(1, 4);
        var children = Enumerable.Range(0, count).Select(_ => RandomNode(random, depth - 1)).ToArray();
        return new Node(type, true, message, children);
    }

    private static List<Part> RandomMessage(Random random)
    {
        var parts = new List<Part>();
        var count = random.Next(0, 7);
        for (var i = 0; i < count; i++)
        {
            parts.Add(random.Next(4) switch
            {
                0 => new Part(PartKind.Word, Words[random.Next(Words.Length)]),
                1 => new Part(PartKind.Guid, string.Empty),
                2 => new Part(PartKind.Integer, string.Empty),
                _ => new Part(PartKind.Quoted, string.Empty),
            });
        }

        return parts;
    }

    /// <summary>Renders a template; volatile parts (GUIDs, integers, quoted values) draw fresh values from <paramref name="random"/>.</summary>
    private static string Render(IReadOnlyList<Part> parts, Random random) =>
        string.Join(' ', parts.Select(part => part.Kind switch
        {
            PartKind.Word => part.Text,
            PartKind.Guid => RandomGuid(random),
            PartKind.Integer => random.Next(0, 1_000_000).ToString(CultureInfo.InvariantCulture),
            _ => "'" + RandomQuotedContent(random) + "'",
        }));

    private static string RandomGuid(Random random)
    {
        var bytes = new byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes).ToString();
    }

    private static string RandomQuotedContent(Random random)
    {
        var length = random.Next(0, 7);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = QuotedAlphabet[random.Next(QuotedAlphabet.Length)];
        }

        return new string(chars);
    }

    private static Exception Build(Node node, Random random, bool thrown)
    {
        var message = Render(node.Message, random);
        var children = node.Children.Select(child => Build(child, random, thrown)).ToArray();
        Exception ex = node.Aggregate
            ? new AggregateException(message, children)
            : Factories[node.Type](message, children.Length == 0 ? null : children[0]);
        return thrown ? Throw(ex) : ex;
    }

    private static Exception Throw(Exception ex)
    {
        try
        {
            throw ex;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    private static void AssertFingerprintShape(string fingerprint) =>
        Assert.Matches("^[0-9a-f]{16}\\z", fingerprint);

    [Fact]
    public void LiveAndCapturedChains_AgreeForThrownAndNeverThrown()
    {
        ForEachIteration(SeedLiveAndCaptured, (_, random) =>
        {
            var template = RandomNode(random, random.Next(1, 5));
            foreach (var thrown in ThrownModes)
            {
                var ex = Build(template, random, thrown);
                Assert.Equal(ExceptionFingerprint.Compute(ex), ExceptionFingerprint.Compute(ExceptionInfo.Capture(ex)));
            }
        });
    }

    [Fact]
    public void VolatileTokens_DoNotChangeFingerprint()
    {
        ForEachIteration(SeedVolatileInvariance, (_, random) =>
        {
            var template = RandomNode(random, random.Next(1, 5));
            var seed = random.Next();
            foreach (var thrown in ThrownModes)
            {
                var first = Build(template, new Random(seed), thrown);
                var second = Build(template, new Random(seed + 1), thrown);
                Assert.Equal(ExceptionFingerprint.Compute(first), ExceptionFingerprint.Compute(second));
            }
        });
    }

    [Fact]
    public void ExceptionType_ChangesFingerprint()
    {
        ForEachIteration(SeedTypeSensitivity, (_, random) =>
        {
            var template = RandomNode(random, random.Next(1, 5));
            if (template.Aggregate)
            {
                // The outermost exception must be a plain exception so that swapping its type changes its own entry.
                template = template with { Aggregate = false, Children = [template.Children[0]] };
            }

            var swapped = template with { Type = (template.Type + 1) % Factories.Length };
            var volatileSeed = random.Next();
            foreach (var thrown in ThrownModes)
            {
                var original = Build(template, new Random(volatileSeed), thrown);
                var mutated = Build(swapped, new Random(volatileSeed), thrown);
                Assert.NotEqual(ExceptionFingerprint.Compute(original), ExceptionFingerprint.Compute(mutated));
            }
        });
    }

    [Fact]
    public void Fingerprint_IsSixteenLowercaseHexAndDeterministic()
    {
        ForEachIteration(SeedShape, (_, random) =>
        {
            var template = RandomNode(random, random.Next(1, 5));
            var options = new FingerprintOptions { FrameDepth = random.Next(1, 4) };
            var ex = Build(template, random, thrown: random.Next(2) == 0);

            var live = ExceptionFingerprint.Compute(ex);
            AssertFingerprintShape(live);
            Assert.Equal(live, ExceptionFingerprint.Compute(ex));

            var withOptions = ExceptionFingerprint.Compute(ex, options);
            AssertFingerprintShape(withOptions);
            Assert.Equal(withOptions, ExceptionFingerprint.Compute(ex, options));

            var chain = ExceptionInfo.Capture(ex);
            var captured = ExceptionFingerprint.Compute(chain);
            AssertFingerprintShape(captured);
            Assert.Equal(captured, ExceptionFingerprint.Compute(chain));
        });
    }

    public static TheoryData<string, string> HostileMessages => new()
    {
        { "empty", string.Empty },
        { "100000 chars", string.Concat(Enumerable.Repeat("word 42 'v' ", 9_000))[..100_000] },
        { "digits only", string.Concat(Enumerable.Repeat("0123456789", 10_000)) },
        { "unpaired surrogate", "\uD800" },
        { "NUL characters", "\0\0 a\0b\0" },
        { "unbalanced apostrophe", "it's 'open and 'more" },
    };

    [Theory]
    [MemberData(nameof(HostileMessages))]
    public void HostileMessage_DoesNotThrowAndFinishesQuickly(string label, string message)
    {
        var stopwatch = Stopwatch.StartNew();

        var plain = new InvalidOperationException(message);
        var thrown = Throw(new FormatException(message));
        _ = ExceptionFingerprint.NormalizeMessage(message);
        _ = ExceptionFingerprint.Compute(plain);
        _ = ExceptionFingerprint.Compute(thrown);
        _ = ExceptionFingerprint.Compute(ExceptionInfo.Capture(thrown));

        stopwatch.Stop();
        Assert.True(stopwatch.ElapsedMilliseconds < 1000, $"{label} took {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Flatten_AggregateInnerAlreadySeen_YieldsEachExceptionOnce()
    {
        var leaf = new FormatException("leaf");
        var middle = new ArgumentException("middle", leaf);
        var aggregate = new AggregateException("aggregate", middle, leaf, middle);

        var flattened = ExceptionFingerprint.Flatten(aggregate).Take(100).ToList();

        Assert.Equal(new Exception[] { aggregate, middle, leaf }, flattened);
        Assert.Equal(ExceptionFingerprint.Compute(aggregate), ExceptionFingerprint.Compute(ExceptionInfo.Capture(aggregate)));
    }

    [Fact]
    public void Flatten_RandomSharedGraphs_TerminateAndYieldDistinctExceptions()
    {
        ForEachIteration(SeedFlattenGraph, (_, random) =>
        {
            var pool = new List<Exception>();
            var count = random.Next(1, 12);
            for (var i = 0; i < count; i++)
            {
                if (pool.Count == 0 || random.Next(2) == 0)
                {
                    var inner = pool.Count > 0 && random.Next(2) == 0 ? pool[random.Next(pool.Count)] : null;
                    pool.Add(new InvalidOperationException($"leaf {i}", inner));
                }
                else
                {
                    var inners = Enumerable.Range(0, random.Next(1, 4)).Select(_ => pool[random.Next(pool.Count)]).ToArray();
                    pool.Add(new AggregateException($"aggregate {i}", inners));
                }
            }

            var root = pool[^1];
            var flattened = ExceptionFingerprint.Flatten(root).Take(count * 4 + 1).ToList();

            Assert.Same(root, flattened[0]);
            Assert.Equal(flattened.Count, flattened.Distinct(ReferenceEqualityComparer.Instance).Count());
            Assert.True(flattened.Count <= pool.Count, $"{flattened.Count} yielded from {pool.Count} exceptions");
        });
    }
}
