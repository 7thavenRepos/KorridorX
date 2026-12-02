using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KorridorX.Services.Webhooks;
using Xunit;

namespace KorridorX.Tests;

public sealed class BlaaizSignaWebhookSignatureTests
{
    private const string Secret = "signa-test-only-secret";
    private const string Payload = "{\"event\":\"merchant.kyc.session.completed\",\"data\":{\"session_id\":\"s-1\",\"result\":\"APPROVED\"}}";
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    [Fact]
    public void AcceptsExactRawBytesIncludingWhitespaceAndUnicode()
    {
        var raw = Encoding.UTF8.GetBytes("{\n  \"name\": \"Ilé ẹ̀kọ́\", \"result\": \"APPROVED\"\n}\r\n");
        var timestamp = Timestamp(Now);

        Assert.True(Verify(raw, Sign(raw, timestamp), timestamp));
    }

    [Theory]
    [InlineData("{ \"event\":\"merchant.kyc.session.completed\",\"data\":{\"session_id\":\"s-1\",\"result\":\"APPROVED\"}}")]
    [InlineData("{\"data\":{\"session_id\":\"s-1\",\"result\":\"APPROVED\"},\"event\":\"merchant.kyc.session.completed\"}")]
    [InlineData("{\"event\":\"merchant.kyc.session.completed\",\"data\":{\"session_id\":\"s-1\",\"result\":\"REJECTED\"}}")]
    public void RejectsChangedWhitespacePropertyOrderOrVerdict(string tamperedPayload)
    {
        var timestamp = Timestamp(Now);
        var signature = Sign(Encoding.UTF8.GetBytes(Payload), timestamp);

        Assert.False(Verify(Encoding.UTF8.GetBytes(tamperedPayload), signature, timestamp));
    }

    [Fact]
    public void RejectsCanonicalSignatureForSpacedPayload()
    {
        var timestamp = Timestamp(Now);
        var raw = Encoding.UTF8.GetBytes("{ \"result\": \"APPROVED\" }");
        var compact = Encoding.UTF8.GetBytes("{\"result\":\"APPROVED\"}");

        Assert.False(Verify(raw, Sign(compact, timestamp), timestamp));
    }

    [Theory]
    [InlineData(-300, true)]
    [InlineData(300, true)]
    [InlineData(-301, false)]
    [InlineData(301, false)]
    public void EnforcesPastAndFutureReplayBoundaries(int signedSecondsFromNow, bool expected)
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var timestamp = Timestamp(Now.AddSeconds(signedSecondsFromNow));

        Assert.Equal(expected, Verify(raw, Sign(raw, timestamp), timestamp));
    }

    [Fact]
    public void RejectsEvenOneTickBeyondReplayBoundary()
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var timestamp = Timestamp(Now.AddMinutes(-5));

        Assert.False(BlaaizSignaWebhookSignature.IsValid(
            raw, Sign(raw, timestamp), timestamp, Secret, Tolerance, Now.AddTicks(1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" 1795608000")]
    [InlineData("1795608000 ")]
    [InlineData("+1795608000")]
    [InlineData("-1795608000")]
    [InlineData("1795608000.0")]
    [InlineData("1795608000000")]
    [InlineData("2026-11-25T12:00:00Z")]
    [InlineData("1795608000,1795608000")]
    [InlineData("١٧٩٥٦٠٨٠٠٠")]
    [InlineData("999999999999999999999999")]
    [InlineData("999999999999")]
    public void RejectsNonSecondsOrMalformedTimestamp(string? timestamp)
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var signature = timestamp is null ? new string('a', 64) : Sign(raw, timestamp);

        Assert.False(Verify(raw, signature, timestamp));
    }

    [Fact]
    public void RejectsChangedTimestampEvenInsideReplayWindow()
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var timestamp = Timestamp(Now);

        Assert.False(Verify(raw, Sign(raw, timestamp), Timestamp(Now.AddSeconds(1))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abcd")]
    [InlineData(" sha256=abcd")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void RejectsMalformedSignature(string? signature)
    {
        Assert.False(Verify(Encoding.UTF8.GetBytes(Payload), signature, Timestamp(Now)));
    }

    [Fact]
    public void RejectsSignaturePrefixWhitespaceAndMultipleHeaderValues()
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var timestamp = Timestamp(Now);
        var signature = Sign(raw, timestamp);

        Assert.False(Verify(raw, "sha256=" + signature, timestamp));
        Assert.False(Verify(raw, " " + signature, timestamp));
        Assert.False(Verify(raw, signature + " ", timestamp));
        Assert.False(Verify(raw, signature + "," + signature, timestamp));
    }

    [Fact]
    public void ComparesDecodedHexBytesAndRejectsWrongSecret()
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var timestamp = Timestamp(Now);
        var signature = Sign(raw, timestamp);

        Assert.True(Verify(raw, signature.ToUpperInvariant(), timestamp));
        Assert.False(BlaaizSignaWebhookSignature.IsValid(raw, signature, timestamp, "wrong-secret", Tolerance, Now));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(301)]
    [InlineData(86400)]
    public void RejectsUnsafeConfiguredTolerance(int seconds)
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var timestamp = Timestamp(Now);

        Assert.False(BlaaizSignaWebhookSignature.IsValid(
            raw, Sign(raw, timestamp), timestamp, Secret, TimeSpan.FromSeconds(seconds), Now));
    }

    [Fact]
    public void RejectsEmptyOrNullBodyAndMissingSecret()
    {
        var raw = Encoding.UTF8.GetBytes(Payload);
        var timestamp = Timestamp(Now);
        var signature = Sign(raw, timestamp);

        Assert.False(Verify(Array.Empty<byte>(), signature, timestamp));
        Assert.False(Verify(null!, signature, timestamp));
        Assert.False(BlaaizSignaWebhookSignature.IsValid(raw, signature, timestamp, "", Tolerance, Now));
        Assert.False(BlaaizSignaWebhookSignature.IsValid(raw, signature, timestamp, "   ", Tolerance, Now));
    }

    private static string Timestamp(DateTimeOffset value) =>
        value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static bool Verify(byte[] raw, string? signature, string? timestamp) =>
        BlaaizSignaWebhookSignature.IsValid(raw, signature, timestamp, Secret, Tolerance, Now);

    // Deliberately independent of the production incremental implementation.
    private static string Sign(byte[] raw, string timestamp)
    {
        var prefix = Encoding.ASCII.GetBytes(timestamp + ".");
        var signedBytes = new byte[prefix.Length + raw.Length];
        Buffer.BlockCopy(prefix, 0, signedBytes, 0, prefix.Length);
        Buffer.BlockCopy(raw, 0, signedBytes, prefix.Length, raw.Length);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        return Convert.ToHexString(hmac.ComputeHash(signedBytes)).ToLowerInvariant();
    }
}
