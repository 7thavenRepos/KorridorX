using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using Microsoft.AspNetCore.DataProtection;

namespace KorridorX.Services.Compliance;

public sealed class BusinessOwnerSignaIdentitySnapshot
{
    public required string Fingerprint { get; init; }
    public required string FullDocumentHash { get; init; }
    public required string ProtectedDocumentHashKey { get; init; }
    public override string ToString() => "Protected business-owner verification snapshot";
}

// No database/provider calls. Existing owner identity ciphertext is decrypted only in memory.
public sealed class BusinessOwnerSignaWorkflowPolicy(IDataProtectionProvider dataProtection)
{
    private const string ExistingIdentityPurpose = "KorridorX.BusinessKyb.OwnerIdentity.v1";
    private const string DocumentKeyPurpose = "KorridorX.BusinessOwnerSigna.DocumentHashKey.v1";

    public BusinessOwnerSignaIdentitySnapshot Capture(BusinessBeneficialOwner owner, Guid attemptId)
    {
        ValidateOwnerFacts(owner);
        if (attemptId == Guid.Empty) throw Review();
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var hash = HashOwnerDocument(owner, key);
            return new BusinessOwnerSignaIdentitySnapshot
            {
                FullDocumentHash = hash,
                ProtectedDocumentHashKey = Convert.ToBase64String(KeyProtector(owner.Id, attemptId).Protect(key)),
                Fingerprint = OwnerFingerprint(owner, hash)
            };
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void ValidateOwnerSnapshot(BusinessOwnerSignaAttempt attempt, BusinessBeneficialOwner owner)
    {
        ValidateOwnerFacts(owner);
        if (attempt.Id == Guid.Empty || attempt.IsDeleted || attempt.BusinessBeneficialOwnerId != owner.Id ||
            attempt.BusinessKybApplicationId != owner.BusinessKybApplicationId)
            throw Review();
        var key = UnprotectKey(attempt, owner);
        try
        {
            var hash = HashOwnerDocument(owner, key);
            if (!SameHash(hash, attempt.FullDocumentHash) ||
                !SameHash(OwnerFingerprint(owner, hash), attempt.OwnerSnapshotFingerprint))
                throw new SignaWorkflowException("OWNER_IDENTITY_CHANGED_REQUIRES_NEW_ATTEMPT");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void ValidateApplicant(BusinessOwnerSignaAttempt attempt, BusinessBeneficialOwner owner,
        BlaaizSignaApplicantData applicant, string expectedDocumentCountryIso3, DateTime utcNow)
    {
        ValidateOwnerSnapshot(attempt, owner);
        var document = applicant.Document;
        if (utcNow.Kind != DateTimeKind.Utc || !SameProviderId(applicant.SessionId, attempt.ProviderSessionId) || document is null ||
            !SignaKycWorkflowPolicy.NameAgrees(owner.FirstName, applicant) ||
            !SignaKycWorkflowPolicy.NameAgrees(owner.LastName, applicant) ||
            !TryCalendarDate(applicant.DateOfBirth, out var dob) || dob != owner.DateOfBirth.Date ||
            !TryCalendarDate(document.ExpiryDate, out var expiry) || expiry != owner.IdExpiryDate.Date || expiry <= utcNow.Date ||
            NormalizeDocumentType(document.Type) != NormalizeDocumentType(owner.IdDocumentType) ||
            !ValidIso3(expectedDocumentCountryIso3) ||
            !string.Equals(document.IssuingCountry, expectedDocumentCountryIso3, StringComparison.OrdinalIgnoreCase))
            throw new SignaWorkflowException("VERIFIED_OWNER_IDENTITY_REQUIRES_REVIEW");
        var key = UnprotectKey(attempt, owner);
        try
        {
            if (!SameHash(HashDocument(document.Number, key), attempt.FullDocumentHash))
                throw new SignaWorkflowException("VERIFIED_OWNER_DOCUMENT_REQUIRES_REVIEW");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static void ValidateSession(BusinessOwnerSignaAttempt attempt, BlaaizSignaSession session,
        string currentConnectionFingerprint)
    {
        string[] requested;
        try { requested = JsonSerializer.Deserialize<string[]>(attempt.RequirementsJson) ?? []; }
        catch (JsonException) { throw new SignaWorkflowException("OWNER_SESSION_BINDING_REQUIRES_REVIEW"); }
        var supported = SignaKycWorkflowPolicy.Requirements(true).ToHashSet(StringComparer.Ordinal);
        if (!SameHash(attempt.ConnectionFingerprint, currentConnectionFingerprint) ||
            !ValidProviderId(session.Id) || !ValidProviderId(attempt.ProviderBusinessId) ||
            requested.Length is < 4 or > 5 || requested.Any(x => !supported.Contains(x)))
            throw new SignaWorkflowException("OWNER_SESSION_BINDING_REQUIRES_REVIEW");
        // Reuse the individual workflow's exact reference/merchant/requirements/terminal-result rules.
        SignaKycWorkflowPolicy.ValidateSessionBinding(new SignaVerificationAttempt
        {
            ProviderSessionId = attempt.ProviderSessionId,
            ProviderBusinessId = attempt.ProviderBusinessId,
            CustomerReference = attempt.CustomerReference,
            RequirementsJson = attempt.RequirementsJson,
            SessionStatus = attempt.SessionStatus ?? SignaVerificationSessionStatus.Created
        }, session);
    }

    public static void ValidateApprovedSession(BusinessOwnerSignaAttempt attempt, BlaaizSignaSession session,
        string currentConnectionFingerprint)
    {
        ValidateSession(attempt, session, currentConnectionFingerprint);
        if (session.Status != "APPROVED" || session.AmlScreening?.Status != "CLEAR" || session.CompletedAt is null)
            throw new SignaWorkflowException("OWNER_IDENTITY_APPROVAL_NOT_CONFIRMED");
    }

    public static string NormalizeDocumentType(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "PASSPORT" => "passport",
        "DRIVERS_LICENSE" or "DRIVING_LICENCE" or "DRIVING_LICENSE" or "DRIVER_LICENSE" => "drivers_license",
        "RESIDENT_PERMIT" or "RESIDENCE_PERMIT" => "resident_permit",
        "ID_CARD" => "id_card",
        _ => throw new SignaWorkflowException("OWNER_DOCUMENT_TYPE_NOT_SUPPORTED")
    };

    private string HashOwnerDocument(BusinessBeneficialOwner owner, byte[] key)
    {
        try
        {
            var number = dataProtection.CreateProtector(ExistingIdentityPurpose).Unprotect(owner.IdentityNumberEncrypted);
            return HashDocument(number, key);
        }
        catch (SignaWorkflowException) { throw; }
        catch { throw new SignaWorkflowException("OWNER_IDENTITY_EVIDENCE_UNAVAILABLE"); }
    }

    private byte[] UnprotectKey(BusinessOwnerSignaAttempt attempt, BusinessBeneficialOwner owner)
    {
        byte[]? key = null;
        try
        {
            key = KeyProtector(owner.Id, attempt.Id).Unprotect(Convert.FromBase64String(attempt.ProtectedDocumentHashKey));
            if (key.Length != 32) throw new CryptographicException();
            return key;
        }
        catch
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            throw new SignaWorkflowException("OWNER_IDENTITY_EVIDENCE_UNAVAILABLE");
        }
    }

    private IDataProtector KeyProtector(Guid ownerId, Guid attemptId) => dataProtection.CreateProtector(
        DocumentKeyPurpose, ownerId.ToString("D"), attemptId.ToString("D"));

    private static string HashDocument(string? number, byte[] key)
    {
        if (number is null || number.Any(char.IsControl)) throw Review();
        var normalized = Normalize(number).Replace(" ", "", StringComparison.Ordinal);
        if (normalized.Length is < 4 or > 150 || normalized.Any(char.IsControl)) throw Review();
        var bytes = Encoding.UTF8.GetBytes(normalized);
        try { return Convert.ToHexString(HMACSHA256.HashData(key, bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string OwnerFingerprint(BusinessBeneficialOwner owner, string hash) => SignaKycWorkflowPolicy.Fingerprint(
        JsonSerializer.Serialize(new
        {
            owner = owner.Id, application = owner.BusinessKybApplicationId,
            first = Normalize(owner.FirstName), last = Normalize(owner.LastName), email = Normalize(owner.Email),
            dob = owner.DateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            country = Normalize(owner.CountryCode), nationality = Normalize(owner.Nationality),
            type = NormalizeDocumentType(owner.IdDocumentType), issuer = Normalize(owner.IdDocumentCountry),
            expiry = owner.IdExpiryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), document = hash
        }));

    private static void ValidateOwnerFacts(BusinessBeneficialOwner owner)
    {
        if (owner.Id == Guid.Empty || owner.BusinessKybApplicationId == Guid.Empty || owner.IsDeleted ||
            string.IsNullOrWhiteSpace(owner.FirstName) || string.IsNullOrWhiteSpace(owner.LastName) ||
            string.IsNullOrWhiteSpace(owner.Email) || string.IsNullOrWhiteSpace(owner.IdentityNumberEncrypted) ||
            owner.CountryCode is not { Length: 2 } || !owner.CountryCode.All(char.IsAsciiLetter) ||
            owner.Nationality is not { Length: 2 } || !owner.Nationality.All(char.IsAsciiLetter) ||
            owner.IdDocumentCountry is not { Length: 2 } || !owner.IdDocumentCountry.All(char.IsAsciiLetter) ||
            owner.DateOfBirth == default || owner.IdExpiryDate == default)
            throw Review();
        _ = NormalizeDocumentType(owner.IdDocumentType);
    }

    private static string Normalize(string? value) => string.Join(" ", (value ?? "").Normalize(NormalizationForm.FormKC)
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToUpperInvariant();
    private static bool TryCalendarDate(string? text, out DateTime value) => DateTime.TryParseExact(text,
        "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    private static bool ValidIso3(string? value) => value is { Length: 3 } && value.All(char.IsAsciiLetter);
    private static bool ValidProviderId(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
    private static bool SameProviderId(string? left, string? right) => ValidProviderId(left) && ValidProviderId(right) && Guid.Parse(left!) == Guid.Parse(right!);
    private static bool SameHash(string? left, string? right)
    {
        if (left is not { Length: 64 } || right is not { Length: 64 }) return false;
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right)); }
        catch (FormatException) { return false; }
    }
    private static SignaWorkflowException Review() => new("OWNER_IDENTITY_SNAPSHOT_REQUIRES_REVIEW");
}
