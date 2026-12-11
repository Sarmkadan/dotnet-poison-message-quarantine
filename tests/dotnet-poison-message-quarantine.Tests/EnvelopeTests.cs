using System.Globalization;
using System.Text;

namespace PoisonMessageQuarantine.Tests;

public class EnvelopeTests
{
    [Theory]
    [InlineData(0, "1")]
    [InlineData(11, "12")]
    public void ToEnvelope_SetsReplayHeaderToNextReplayCount(int replayCount, string expected)
    {
        var message = Samples.Message("m1", "fp") with { ReplayCount = replayCount };

        var envelope = message.ToEnvelope();

        Assert.Equal(expected, envelope.Headers["x-quarantine-replay"]);
    }

    [Fact]
    public void ToEnvelope_ReplayHeaderUsesAsciiDigitsUnderArabicCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            var message = Samples.Message("m1", "fp") with { ReplayCount = 11 };

            var replay = message.ToEnvelope().Headers["x-quarantine-replay"];

            Assert.Equal("12", replay);
            Assert.All(replay, c => Assert.InRange(c, '0', '9'));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ToEnvelope_OverwritesSpoofedFingerprintAndPreservesOtherHeaders()
    {
        var originalHeaders = new Dictionary<string, string>
        {
            ["x-quarantine-fingerprint"] = "spoofed",
            ["content-type"] = "application/json",
            ["x-trace-id"] = "abc123",
        };
        var message = Samples.Message("m1", "fp-real") with { Headers = originalHeaders };

        var envelope = message.ToEnvelope();

        Assert.Equal("fp-real", envelope.Headers["x-quarantine-fingerprint"]);
        Assert.Equal("application/json", envelope.Headers["content-type"]);
        Assert.Equal("abc123", envelope.Headers["x-trace-id"]);
        Assert.Equal(4, envelope.Headers.Count);
    }

    [Fact]
    public void ToEnvelope_DoesNotMutateSourceHeaders()
    {
        var originalHeaders = new Dictionary<string, string>
        {
            ["x-quarantine-fingerprint"] = "spoofed",
            ["x-quarantine-replay"] = "99",
        };
        var message = Samples.Message("m1", "fp-real") with { Headers = originalHeaders };

        _ = message.ToEnvelope();

        Assert.Equal(2, message.Headers.Count);
        Assert.Equal("spoofed", message.Headers["x-quarantine-fingerprint"]);
        Assert.Equal("99", message.Headers["x-quarantine-replay"]);
        Assert.Equal(2, originalHeaders.Count);
    }

    [Fact]
    public void ToEnvelope_DeliveryAttemptIsOneRegardlessOfAttempts()
    {
        var message = Samples.Message("m1", "fp") with { Attempts = 7 };

        var envelope = message.ToEnvelope();

        Assert.Equal(1, envelope.DeliveryAttempt);
    }

    [Fact]
    public void ToEnvelope_EmptyPayloadIsForwardedByteForByte()
    {
        var message = Samples.Message("m1", "fp") with { Payload = [] };

        var envelope = message.ToEnvelope();

        Assert.True(envelope.Payload.Span.SequenceEqual(message.Payload));
        Assert.Equal(0, envelope.Payload.Length);
    }

    [Fact]
    public void ToEnvelope_OneMebibytePayloadIsForwardedByteForByte()
    {
        var payload = new byte[1024 * 1024];
        Random.Shared.NextBytes(payload);
        var message = Samples.Message("m1", "fp") with { Payload = payload };

        var envelope = message.ToEnvelope();

        Assert.Equal(payload.Length, envelope.Payload.Length);
        Assert.True(envelope.Payload.Span.SequenceEqual(message.Payload));
    }

    [Fact]
    public void FromText_EncodesPayloadAsUtf8()
    {
        var envelope = MessageEnvelope.FromText("id", "q", "héllo €");

        Assert.Equal(
            new byte[] { 0x68, 0xC3, 0xA9, 0x6C, 0x6C, 0x6F, 0x20, 0xE2, 0x82, 0xAC },
            envelope.Payload.ToArray());
    }

    [Fact]
    public void FromText_NullHeadersBecomeEmptyDictionary()
    {
        var envelope = MessageEnvelope.FromText("id", "q", "body", headers: null);

        Assert.NotNull(envelope.Headers);
        Assert.Empty(envelope.Headers);
    }

    [Fact]
    public void FromText_DeliveryAttemptDefaultsToOne()
    {
        var envelope = MessageEnvelope.FromText("id", "q", "body");

        Assert.Equal(1, envelope.DeliveryAttempt);
    }

    [Fact]
    public void PayloadText_InvalidUtf8IsDecodedWithReplacementCharacter()
    {
        var message = Samples.Message("m1", "fp") with { Payload = [0xFF] };

        var text = message.PayloadText;

        Assert.Contains("�", text);
    }
}
