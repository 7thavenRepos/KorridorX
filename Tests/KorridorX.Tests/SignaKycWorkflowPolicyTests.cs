using System.Text.Json;
using KorridorX.Dtos.Compliance;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Lookups;
using KorridorX.Models.Providers;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Compliance;

namespace KorridorX.Tests;

public sealed class SignaKycWorkflowPolicyTests
{
    [Theory]
    [InlineData("AML_SCREENING")]
    [InlineData("DOCUMENTS")]
    [InlineData("PROOF_OF_ADDRESS")]
    public void Narrower_approved_sessions_cannot_establish_full_identity(string requirement)
    {
        var attempt = Attempt();
        var session = Session(attempt);
        attempt.RequirementsJson = JsonSerializer.Serialize(new[] { requirement });
        session.Requirements = [requirement];
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateSession(attempt, session));
    }

    [Theory]
    [InlineData("merchant")]
    [InlineData("person")]
    [InlineData("session")]
    [InlineData("mode")]
    public void Approval_must_match_the_stored_connection_person_and_exact_session(string mismatch)
    {
        var attempt = Attempt();
        var session = Session(attempt);
        switch (mismatch)
        {
            case "merchant": session.BusinessId = Guid.NewGuid().ToString(); break;
            case "person": session.CustomerReference = "another-person"; break;
            case "session": session.Id = Guid.NewGuid().ToString(); break;
            case "mode": session.FulfilmentMode = "HEADLESS"; break;
        }
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateSession(attempt, session));
    }

    [Theory]
    [InlineData("PENDING")]
    [InlineData("MATCH")]
    [InlineData("NOT_PERFORMED")]
    public void Identity_approval_requires_clear_screening(string screening)
    {
        var attempt = Attempt();
        var session = Session(attempt);
        session.AmlScreening!.Status = screening;
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateSession(attempt, session));
    }

    [Fact]
    public void Required_checks_may_be_reordered_but_not_duplicated()
    {
        var attempt = Attempt();
        var session = Session(attempt);
        session.Requirements = session.Requirements.Reverse().ToArray();
        SignaKycWorkflowPolicy.ValidateSession(attempt, session);
        session.Requirements = session.Requirements.Append("DOCUMENTS").ToArray();
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateSession(attempt, session));
    }

    [Fact]
    public void UUID_casing_does_not_create_a_false_subject_or_merchant_mismatch()
    {
        var attempt = Attempt();
        var session = Session(attempt);
        session.Id = session.Id.ToUpperInvariant();
        session.BusinessId = session.BusinessId.ToUpperInvariant();
        SignaKycWorkflowPolicy.ValidateSession(attempt, session);
        Assert.False(SignaKycWorkflowPolicy.SameProviderId(session.Id, "not-a-provider-uuid"));
    }

    [Fact]
    public void Created_session_setup_is_recovered_with_the_same_create_contract()
    {
        var attempt = Attempt();
        attempt.SessionStatus = SignaVerificationSessionStatus.Created;
        Assert.True(SignaKycWorkflowPolicy.NeedsCreateRecovery(attempt));
        attempt.SessionStatus = SignaVerificationSessionStatus.AwaitingInput;
        Assert.False(SignaKycWorkflowPolicy.NeedsCreateRecovery(attempt));
        attempt.ProviderSessionId = null;
        attempt.SessionStatus = SignaVerificationSessionStatus.CreationUnknown;
        Assert.True(SignaKycWorkflowPolicy.NeedsCreateRecovery(attempt));
    }

    [Fact]
    public void A_new_application_ID_does_not_bypass_final_person_level_history()
    {
        var old = Attempt();
        old.KycApplicationId = Guid.NewGuid();
        old.IsCurrent = false;
        old.IsDeleted = true;
        old.SessionStatus = SignaVerificationSessionStatus.Rejected;
        old.RejectionType = "FINAL";
        Assert.ThrowsAny<InvalidOperationException>(() =>
            SignaKycWorkflowPolicy.ValidateProfileHistory([old], Guid.NewGuid()));
    }

    [Fact]
    public void Retained_current_attempts_cannot_be_recreated_as_a_new_identity_check()
    {
        var attempt = Attempt();
        attempt.KycApplicationId = Guid.NewGuid();
        attempt.IsDeleted = true;
        Assert.ThrowsAny<InvalidOperationException>(() =>
            SignaKycWorkflowPolicy.ValidateProfileHistory([attempt], attempt.KycApplicationId));
        attempt.IsDeleted = false;
        Assert.ThrowsAny<InvalidOperationException>(() =>
            SignaKycWorkflowPolicy.ValidateProfileHistory([attempt], Guid.NewGuid()));
        SignaKycWorkflowPolicy.ValidateProfileHistory([attempt], attempt.KycApplicationId);
    }

    [Theory]
    [InlineData("REJECTED")]
    [InlineData("PENDING")]
    [InlineData("PROCESSING")]
    public void A_concurrent_nonverified_customer_event_cannot_be_overwritten_by_an_older_read(string changedStatus)
    {
        var start = DateTime.UtcNow;
        var mapping = new ProviderCustomer { ProviderStatus = "PENDING", LastSyncedAt = start.AddMinutes(-1), LastUpdatedAt = start.AddMinutes(-1) };
        var snapshot = new SignaPaymentCustomerReadSnapshot(mapping.Id, mapping.ProviderStatus, mapping.LastSyncedAt, mapping.LastUpdatedAt, start);
        mapping.ProviderStatus = changedStatus;
        mapping.LastSyncedAt = start.AddSeconds(1);
        mapping.LastUpdatedAt = start.AddSeconds(1);
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidatePaymentCustomerReadSnapshot(snapshot, mapping));
    }

    [Fact]
    public void Unchanged_older_customer_state_does_not_preempt_a_fresh_provider_confirmation()
    {
        var start = DateTime.UtcNow;
        var mapping = new ProviderCustomer { ProviderStatus = "REJECTED", LastSyncedAt = start.AddDays(-1), LastUpdatedAt = start.AddDays(-1) };
        var snapshot = new SignaPaymentCustomerReadSnapshot(mapping.Id, mapping.ProviderStatus, mapping.LastSyncedAt, mapping.LastUpdatedAt, start);
        SignaKycWorkflowPolicy.ValidatePaymentCustomerReadSnapshot(snapshot, mapping);
        mapping.ProviderStatus = "VERIFIED";
        mapping.LastSyncedAt = start.AddSeconds(1);
        SignaKycWorkflowPolicy.ValidatePaymentCustomerReadSnapshot(snapshot, mapping);
    }

    [Fact]
    public void A_terminal_verdict_cannot_be_regressed_by_a_late_response()
    {
        var attempt = Attempt();
        attempt.SessionStatus = SignaVerificationSessionStatus.Approved;
        var session = Session(attempt);
        session.Status = "IN_REVIEW";
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateSession(attempt, session));
    }

    [Theory]
    [InlineData(SignaVerificationSessionStatus.Rejected, "FINAL", "MATCH", false)]
    [InlineData(SignaVerificationSessionStatus.Rejected, "FINAL", "NOT_PERFORMED", false)]
    [InlineData(SignaVerificationSessionStatus.Rejected, "RETRYABLE", "NOT_PERFORMED", true)]
    [InlineData(SignaVerificationSessionStatus.Approved, null, "CLEAR", false)]
    [InlineData(SignaVerificationSessionStatus.InReview, null, "PENDING", false)]
    [InlineData(SignaVerificationSessionStatus.Expired, null, "NOT_PERFORMED", true)]
    [InlineData(SignaVerificationSessionStatus.Cancelled, null, "NOT_PERFORMED", true)]
    public void Retry_policy_preserves_final_rejections_and_open_attempts(SignaVerificationSessionStatus status,
        string? rejection, string? aml, bool allowed)
    {
        var attempt = Attempt();
        attempt.SessionStatus = status; attempt.RejectionType = rejection; attempt.AmlStatus = aml;
        Assert.Equal(allowed, SignaKycWorkflowPolicy.CanStartNewAttempt(attempt));
    }

    [Fact]
    public void An_approved_session_still_exposes_pending_customer_association()
    {
        var attempt = Attempt();
        attempt.SessionStatus = SignaVerificationSessionStatus.Approved;
        attempt.AssociationStatus = SignaCustomerAssociationStatus.Pending;
        Assert.Equal("IdentityApprovedAwaitingAssociation", SignaKycWorkflowPolicy.Stage(attempt, false));
        Assert.Equal("IdentityApprovedAssociating", SignaKycWorkflowPolicy.Stage(attempt, true));
        attempt.AssociationStatus = SignaCustomerAssociationStatus.Unknown;
        Assert.Equal("AssociationRequiresReview", SignaKycWorkflowPolicy.Stage(attempt, true));
    }

    [Fact]
    public void Verified_applicant_must_match_the_subject_and_supported_identity()
    {
        var attempt = Attempt();
        var applicant = Applicant(attempt);
        var profile = new CustomerProfile { FirstName = "Ada", LastName = "Obi", DateOfBirth = new DateTime(1990, 4, 17) };
        Assert.Equal("passport", SignaKycWorkflowPolicy.ValidateApplicant(attempt, profile, applicant).Type);
        applicant.DateOfBirth = "1991-04-17";
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateApplicant(attempt, profile, applicant));
        applicant = Applicant(attempt);
        applicant.Document!.Type = "NATIONAL_ID";
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateApplicant(attempt, profile, applicant));
        applicant = Applicant(attempt);
        applicant.SessionId = Guid.NewGuid().ToString();
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateApplicant(attempt, profile, applicant));
    }

    [Fact]
    public void Name_matching_uses_whole_verified_name_tokens()
    {
        var applicant = new BlaaizSignaApplicantData { FirstName = "Ada Marie", LastName = "Obi" };
        Assert.True(SignaKycWorkflowPolicy.NameAgrees("Ada", applicant));
        Assert.True(SignaKycWorkflowPolicy.NameAgrees("  MARIE  ", applicant));
        Assert.False(SignaKycWorkflowPolicy.NameAgrees("Ad", applicant));
        Assert.False(SignaKycWorkflowPolicy.NameAgrees("", applicant));
    }

    [Fact]
    public void A_foreign_passport_does_not_change_or_invalidate_configured_residence()
    {
        var attempt = Attempt();
        var applicant = Applicant(attempt);
        applicant.Country = "NGA";
        applicant.Nationality = "NGA";
        applicant.Document!.IssuingCountry = "NGA";
        var profile = new CustomerProfile { FirstName = "Ada", LastName = "Obi", DateOfBirth = new DateTime(1990, 4, 17), CountryCode = "CA" };
        var residence = new Country { Code = "CA", Iso3Code = "CAN", IsSupported = true };
        Assert.Equal("passport", SignaKycWorkflowPolicy.ValidateApplicant(attempt, profile, applicant).Type);
        SignaKycWorkflowPolicy.ValidateResidence(profile, residence);
        Assert.Equal("CA", profile.CountryCode);
        residence.IsSupported = false;
        Assert.ThrowsAny<InvalidOperationException>(() => SignaKycWorkflowPolicy.ValidateResidence(profile, residence));
    }

    [Fact]
    public void The_launch_DTO_cannot_leak_its_bearer_link_through_ToString()
    {
        const string link = "https://id.example.test/c/live-bearer-credential";
        var dto = new SignaKycLaunchDto(Guid.NewGuid(), Guid.NewGuid(), link, DateTime.UtcNow.AddMinutes(10));
        Assert.DoesNotContain(link, dto.ToString());
        Assert.DoesNotContain("live-bearer-credential", dto.ToString());
    }

    private static SignaVerificationAttempt Attempt() => new()
    {
        ProviderBusinessId = "9d4c4ec5-572d-49de-a362-f01ed09f2b1b",
        ProviderSessionId = "9f2c7b41-6d3e-4c8a-9a20-1e6f0b5d7c33",
        CustomerReference = "kx-person-test",
        RequirementsJson = JsonSerializer.Serialize(SignaKycWorkflowPolicy.Requirements(false))
    };

    private static BlaaizSignaSession Session(SignaVerificationAttempt attempt) => new()
    {
        Id = attempt.ProviderSessionId!, BusinessId = attempt.ProviderBusinessId!, CustomerReference = attempt.CustomerReference,
        Requirements = SignaKycWorkflowPolicy.Requirements(false), FulfilmentMode = "HOSTED", Status = "APPROVED",
        CompletedAt = DateTime.UtcNow, AmlScreening = new() { Status = "CLEAR" }
    };

    private static BlaaizSignaApplicantData Applicant(SignaVerificationAttempt attempt) => new()
    {
        SessionId = attempt.ProviderSessionId!, FirstName = "Ada", LastName = "Obi", DateOfBirth = "1990-04-17",
        Document = new() { Type = "PASSPORT", Number = "TEST-12345", IssuingCountry = "NGA", ExpiryDate = DateTime.UtcNow.AddYears(5).ToString("yyyy-MM-dd") }
    };
}
