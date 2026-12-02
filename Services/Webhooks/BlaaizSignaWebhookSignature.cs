using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace KorridorX.Services.Webhooks;

/// <summary>
/// Validates Signa's timestamp-dot-raw-body signature. Unlike the legacy
/// payment-webhook verifier, this never parses or canonicalizes the body.
/// </summary>
public static class BlaaizSignaWebhookSignature
{
    private static readonly TimeSpan MaximumTolerance = TimeSpan.FromMinutes(5);

    public static bool IsValid(
        byte[] rawPayload,
        string? signature,
        string? timestamp,
        string secret,
        TimeSpan tolerance,
        DateTimeOffset now)
    {
        if (rawPayload is null || rawPayload.Length == 0 ||
            string.IsNullOrWhiteSpace(secret) ||
            signature is null || signature.Length != 64 ||
            string.IsNullOrEmpty(timestamp) || timestamp.Length > 12 ||
            tolerance <= TimeSpan.Zero || tolerance > MaximumTolerance)
        {
            return false;
        }

        // The wire header is Unix seconds, not milliseconds, a formatted date,
        // or a list of values. Preserve these exact digits in the signed prefix.
        foreach (var character in timestamp)
        {
            if (character is < '0' or > '9')
                return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;

        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        // Bound past and future clock skew symmetrically, including subsecond
        // precision at the boundary. A bad configured tolerance must fail shut.
        if ((now - signedAt).Duration() > tolerance)
            return false;

        byte[] suppliedHash;
        try
        {
            // Exact-length hexadecimal only: no whitespace or sha256= prefix.
            suppliedHash = Convert.FromHexString(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.ASCII.GetBytes(timestamp + "."));
        hmac.AppendData(rawPayload);
        var expectedHash = hmac.GetHashAndReset();
        return CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash);
    }
}
