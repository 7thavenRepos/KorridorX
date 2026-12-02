using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Compliance;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Xunit;

namespace KorridorX.Tests;

public sealed class BusinessOwnerSignaWorkflowPolicyTests
{
    private const string Number = "AB-OWNER-98761234";
    private const string Fingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private static readonly DateTime Now = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Full_document_digests_are_randomized_per_attempt_and_plaintext_never_enters_snapshot()
    {
        var f = new Fixture();
        var first = f.Policy.Capture(f.Owner, Guid.NewGuid());
        var second = f.Policy.Capture(f.Owner, Guid.NewGuid());
        Assert.NotEqual(first.FullDocumentHash, second.FullDocumentHash);
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.NotEqual(first.ProtectedDocumentHashKey, second.ProtectedDocumentHashKey);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Number))), first.FullDocumentHash);
        Assert.DoesNotContain(Number, JsonSerializer.Serialize(first));
        Assert.DoesNotContain(Number, first.ToString());
    }

    [Fact]
    public void Reprotecting_same_owner_document_does_not_change_person_identity()
    {
        var f = new Fixture();
        f.Owner.IdentityNumberEncrypted = f.Protect(Number);
        f.Policy.ValidateOwnerSnapshot(f.Attempt, f.Owner);
        f.Policy.ValidateApplicant(f.Attempt, f.Owner, f.Applicant(), "NGA", Now);
    }

    [Theory]
    [InlineData("first")]
    [InlineData("last")]
    [InlineData("email")]
    [InlineData("dob")]
    [InlineData("country")]
    [InlineData("nationality")]
    [InlineData("type")]
    [InlineData("issuer")]
    [InlineData("expiry")]
    [InlineData("document")]
    public void Changed_owner_person_facts_invalidate_the_immutable_attempt(string changed)
    {
        var f = new Fixture();
        switch (changed)
        {
            case "first": f.Owner.FirstName = "Different"; break;
            case "last": f.Owner.LastName = "Different"; break;
            case "email": f.Owner.Email = "different@example.test"; break;
            case "dob": f.Owner.DateOfBirth = f.Owner.DateOfBirth.AddDays(1); break;
            case "country": f.Owner.CountryCode = "GB"; break;
            case "nationality": f.Owner.Nationality = "GB"; break;
            case "type": f.Owner.IdDocumentType = "id_card"; break;
            case "issuer": f.Owner.IdDocumentCountry = "GB"; break;
            case "expiry": f.Owner.IdExpiryDate = f.Owner.IdExpiryDate.AddDays(1); break;
            case "document": f.Owner.IdentityNumberEncrypted = f.Protect("DIFFERENT-PREFIX-1234"); break;
        }
        var error = AssertWorkflowError("OWNER_IDENTITY_CHANGED_REQUIRES_NEW_ATTEMPT",
            () => f.Policy.ValidateOwnerSnapshot(f.Attempt, f.Owner));
        Assert.DoesNotContain(Number, error.ToString());
    }

    [Theory]
    [InlineData("wrong-owner")]
    [InlineData("wrong-attempt")]
    [InlineData("wrong-application")]
    [InlineData("tampered-key")]
    [InlineData("tampered-hash")]
    [InlineData("tampered-snapshot")]
    [InlineData("deleted")]
    public void Cross_owner_or_ciphertext_tampering_cannot_reuse_verification(string changed)
    {
        var f = new Fixture();
        switch (changed)
        {
            case "wrong-owner": f.Attempt.BusinessBeneficialOwnerId = Guid.NewGuid(); break;
            case "wrong-attempt": f.Attempt.Id = Guid.NewGuid(); break;
            case "wrong-application": f.Attempt.BusinessKybApplicationId = Guid.NewGuid(); break;
            case "tampered-key": f.Attempt.ProtectedDocumentHashKey = "invalid-key-ciphertext"; break;
            case "tampered-hash": f.Attempt.FullDocumentHash = new string('B', 64); break;
            case "tampered-snapshot": f.Attempt.OwnerSnapshotFingerprint = new string('B', 64); break;
            case "deleted": f.Attempt.IsDeleted = true; break;
        }
        var expectedCode = changed switch
        {
            "wrong-owner" or "wrong-application" or "deleted" => "OWNER_IDENTITY_SNAPSHOT_REQUIRES_REVIEW",
            "wrong-attempt" or "tampered-key" => "OWNER_IDENTITY_EVIDENCE_UNAVAILABLE",
            "tampered-hash" or "tampered-snapshot" => "OWNER_IDENTITY_CHANGED_REQUIRES_NEW_ATTEMPT",
            _ => throw new ArgumentOutOfRangeException(nameof(changed))
        };
        var error = AssertWorkflowError(expectedCode, () => f.Policy.ValidateOwnerSnapshot(f.Attempt, f.Owner));
        Assert.DoesNotContain(Number, error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void Foreign_passport_can_match_master_issuer_without_residence_equality_or_KYB_mutation()
    {
        var f = new Fixture(); // Canadian resident, Nigerian passport.
        var applicant = f.Applicant();
        applicant.Country = "CAN";
        f.Policy.ValidateApplicant(f.Attempt, f.Owner, applicant, "NGA", Now);
        BusinessOwnerSignaWorkflowPolicy.ValidateApprovedSession(f.Attempt, f.Session(), Fingerprint);
        Assert.Equal("PENDING", f.Owner.ProviderStatus);
        Assert.False(f.Owner.AreIdentityFilesAttachedToProvider);
        Assert.Null(f.Owner.IdentityFrontProviderFileId);
    }

    [Theory]
    [InlineData("passport", "PASSPORT")]
    [InlineData("drivers_license", "DRIVERS_LICENSE")]
    [InlineData("resident_permit", "RESIDENCE_PERMIT")]
    [InlineData("id_card", "ID_CARD")]
    public void Supported_owner_document_types_match_complete_verified_identity(string ownerType, string providerType)
    {
        var f = new Fixture(ownerType);
        var applicant = f.Applicant();
        applicant.Document!.Type = providerType;
        f.Policy.ValidateApplicant(f.Attempt, f.Owner, applicant, "NGA", Now);
    }

    [Theory]
    [InlineData("document-prefix")]
    [InlineData("name")]
    [InlineData("dob")]
    [InlineData("session")]
    [InlineData("issuer")]
    [InlineData("expiry")]
    [InlineData("type")]
    public void Applicant_must_match_full_document_and_frozen_owner_identity(string changed)
    {
        var f = new Fixture();
        var applicant = f.Applicant();
        switch (changed)
        {
            case "document-prefix": applicant.Document!.Number = "DIFFERENT-PREFIX-1234"; break;
            case "name": applicant.LastName = "Different"; break;
            case "dob": applicant.DateOfBirth = "1990-04-18"; break;
            case "session": applicant.SessionId = Guid.NewGuid().ToString("D"); break;
            case "issuer": applicant.Document!.IssuingCountry = "CAN"; break;
            case "expiry": applicant.Document!.ExpiryDate = "2040-04-18"; break;
            case "type": applicant.Document!.Type = "ID_CARD"; break;
        }
        var expectedCode = changed switch
        {
            "document-prefix" => "VERIFIED_OWNER_DOCUMENT_REQUIRES_REVIEW",
            "name" or "dob" or "session" or "issuer" or "expiry" or "type" => "VERIFIED_OWNER_IDENTITY_REQUIRES_REVIEW",
            _ => throw new ArgumentOutOfRangeException(nameof(changed))
        };
        AssertWorkflowError(expectedCode, () => f.Policy.ValidateApplicant(f.Attempt, f.Owner, applicant, "NGA", Now));
    }

    [Theory]
    [InlineData("NG")]
    [InlineData("")]
    [InlineData("000")]
    public void Document_issuer_requires_explicit_master_alpha3_mapping(string expected)
    {
        var f = new Fixture();
        AssertWorkflowError("VERIFIED_OWNER_IDENTITY_REQUIRES_REVIEW",
            () => f.Policy.ValidateApplicant(f.Attempt, f.Owner, f.Applicant(), expected, Now));
    }

    [Fact]
    public void Expired_verified_document_cannot_approve_even_when_owner_snapshot_matches()
    {
        var f = new Fixture(expiry: new DateTime(2029, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        AssertWorkflowError("VERIFIED_OWNER_IDENTITY_REQUIRES_REVIEW",
            () => f.Policy.ValidateApplicant(f.Attempt, f.Owner, f.Applicant(), "NGA", Now));
    }

    [Theory]
    [InlineData("merchant")]
    [InlineData("session")]
    [InlineData("reference")]
    [InlineData("mode")]
    [InlineData("connection")]
    [InlineData("requirements")]
    [InlineData("duplicate-requirement")]
    [InlineData("aml-match")]
    [InlineData("completed-missing")]
    public void Owner_session_binding_and_full_approval_checks_are_mandatory(string changed)
    {
        var f = new Fixture();
        var session = f.Session();
        var connection = Fingerprint;
        switch (changed)
        {
            case "merchant": session.BusinessId = Guid.NewGuid().ToString("D"); break;
            case "session": session.Id = Guid.NewGuid().ToString("D"); break;
            case "reference": session.CustomerReference = "other-owner"; break;
            case "mode": session.FulfilmentMode = "HEADLESS"; break;
            case "connection": connection = new string('B', 64); break;
            case "requirements": session.Requirements = ["AML_SCREENING"]; break;
            case "duplicate-requirement": session.Requirements = session.Requirements.Concat(new[] { "DOCUMENTS" }).ToArray(); break;
            case "aml-match": session.AmlScreening!.Status = "MATCH"; break;
            case "completed-missing": session.CompletedAt = null; break;
        }
        var expectedCode = changed switch
        {
            "connection" => "OWNER_SESSION_BINDING_REQUIRES_REVIEW",
            "aml-match" or "completed-missing" => "OWNER_IDENTITY_APPROVAL_NOT_CONFIRMED",
            "merchant" or "session" or "reference" or "mode" or "requirements" or "duplicate-requirement" => "SESSION_RESPONSE_BINDING_MISMATCH",
            _ => throw new ArgumentOutOfRangeException(nameof(changed))
        };
        AssertWorkflowError(expectedCode,
            () => BusinessOwnerSignaWorkflowPolicy.ValidateApprovedSession(f.Attempt, session, connection));
    }

    [Theory]
    [InlineData("REJECTED")]
    [InlineData("EXPIRED")]
    [InlineData("CANCELLED")]
    [InlineData("IN_REVIEW")]
    public void Legitimate_non_approved_results_can_be_recorded_but_never_prove_owner_approval(string status)
    {
        var f = new Fixture();
        var session = f.Session();
        session.Status = status;
        BusinessOwnerSignaWorkflowPolicy.ValidateSession(f.Attempt, session, Fingerprint);
        AssertWorkflowError("OWNER_IDENTITY_APPROVAL_NOT_CONFIRMED",
            () => BusinessOwnerSignaWorkflowPolicy.ValidateApprovedSession(f.Attempt, session, Fingerprint));
    }

    [Fact]
    public void Approved_result_with_AML_match_remains_bound_for_a_case_but_cannot_approve_owner()
    {
        var f = new Fixture();
        var session = f.Session();
        session.AmlScreening = new BlaaizSignaAmlScreening { Status = "MATCH", MatchTypes = ["SANCTIONS"] };
        BusinessOwnerSignaWorkflowPolicy.ValidateSession(f.Attempt, session, Fingerprint);
        AssertWorkflowError("OWNER_IDENTITY_APPROVAL_NOT_CONFIRMED",
            () => BusinessOwnerSignaWorkflowPolicy.ValidateApprovedSession(f.Attempt, session, Fingerprint));
        Assert.Equal("PENDING", f.Owner.ProviderStatus);
        Assert.False(f.Owner.AreIdentityFilesAttachedToProvider);
    }

    [Fact]
    public void Owner_feature_is_disabled_by_default_and_enabled_configuration_requires_the_global_merchant()
    {
        var owner = new BusinessOwnerSignaOptions();
        var global = new SignaOptions();
        var provider = new BlaaizOptions();
        var validator = new BusinessOwnerSignaOptionsValidator(Options.Create(global), Options.Create(provider));
        Assert.False(owner.IsEnabled);
        Assert.True(validator.Validate(null, owner).Succeeded);
        owner.IsEnabled = true;
        Assert.True(validator.Validate(null, owner).Failed);
        global.IsEnabled = true;
        provider.IsEnabled = true;
        global.ProviderBusinessId = Guid.NewGuid().ToString("D");
        Assert.True(validator.Validate(null, owner).Succeeded);
    }

    // The workflow exception is intentionally internal to the backend assembly.
    // Assert its exact runtime contract without a compile-time reference across assemblies.
    private static InvalidOperationException AssertWorkflowError(string expectedCode, Action action)
    {
        var error = Assert.ThrowsAny<InvalidOperationException>(action);
        Assert.Equal("KorridorX.Services.Compliance.SignaWorkflowException", error.GetType().FullName);
        var code = error.GetType().GetProperty("Code", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(code);
        Assert.Equal(typeof(string), code!.PropertyType);
        Assert.Equal(expectedCode, code.GetValue(error) as string);
        return error;
    }

    private sealed class Fixture
    {
        private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();
        public readonly BusinessOwnerSignaWorkflowPolicy Policy;
        public readonly BusinessBeneficialOwner Owner;
        public readonly BusinessOwnerSignaAttempt Attempt;
        public Fixture(string type = "passport", DateTime? expiry = null)
        {
            Policy = new BusinessOwnerSignaWorkflowPolicy(_protection);
            Owner = new BusinessBeneficialOwner
            {
                Id = Guid.NewGuid(), BusinessKybApplicationId = Guid.NewGuid(), FirstName = "Ada", LastName = "Obi",
                Email = "ada@example.test", DateOfBirth = new DateTime(1990, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                CountryCode = "CA", Nationality = "NG", IdDocumentCountry = "NG", IdDocumentType = type,
                IdExpiryDate = expiry ?? new DateTime(2040, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                IdentityNumberEncrypted = Protect(Number), IdentityNumberLastFour = "1234"
            };
            var id = Guid.NewGuid();
            var captured = Policy.Capture(Owner, id);
            Attempt = new BusinessOwnerSignaAttempt
            {
                Id = id, BusinessKybApplicationId = Owner.BusinessKybApplicationId, BusinessBeneficialOwnerId = Owner.Id,
                OwnerSnapshotFingerprint = captured.Fingerprint, FullDocumentHash = captured.FullDocumentHash,
                ProtectedDocumentHashKey = captured.ProtectedDocumentHashKey, ConnectionFingerprint = Fingerprint,
                ProviderBusinessId = Guid.NewGuid().ToString("D"), ProviderSessionId = Guid.NewGuid().ToString("D"),
                CustomerReference = "owner-attempt-1", RequirementsJson = JsonSerializer.Serialize(SignaKycWorkflowPolicy.Requirements(true))
            };
        }
        public string Protect(string number) => _protection.CreateProtector("KorridorX.BusinessKyb.OwnerIdentity.v1").Protect(number);
        public BlaaizSignaApplicantData Applicant() => new()
        {
            SessionId = Attempt.ProviderSessionId!, FirstName = "Ada", LastName = "Obi", DateOfBirth = "1990-04-17",
            Country = "CAN", Nationality = "NGA", Document = new BlaaizSignaApplicantDocument
            {
                Type = BusinessOwnerSignaWorkflowPolicy.NormalizeDocumentType(Owner.IdDocumentType).ToUpperInvariant(),
                Number = Number, IssuingCountry = "NGA", ExpiryDate = Owner.IdExpiryDate.ToString("yyyy-MM-dd")
            }
        };
        public BlaaizSignaSession Session() => new()
        {
            Id = Attempt.ProviderSessionId!, BusinessId = Attempt.ProviderBusinessId, CustomerReference = Attempt.CustomerReference,
            FulfilmentMode = "HOSTED", Status = "APPROVED", Requirements = SignaKycWorkflowPolicy.Requirements(true),
            CompletedAt = Now.AddMinutes(-1), AmlScreening = new BlaaizSignaAmlScreening { Status = "CLEAR" }
        };
    }
}
