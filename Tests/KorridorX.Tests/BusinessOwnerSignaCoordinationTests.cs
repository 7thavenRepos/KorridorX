using KorridorX.Dtos.Compliance;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Services.Compliance;
using Xunit;

namespace KorridorX.Tests;

public sealed class BusinessOwnerSignaCoordinationTests
{
    [Theory]
    [InlineData(SignaVerificationSessionStatus.Created, true)]
    [InlineData(SignaVerificationSessionStatus.AwaitingInput, true)]
    [InlineData(SignaVerificationSessionStatus.InReview, true)]
    [InlineData(SignaVerificationSessionStatus.Approved, true)]
    [InlineData(SignaVerificationSessionStatus.Rejected, false)]
    [InlineData(SignaVerificationSessionStatus.Expired, false)]
    [InlineData(SignaVerificationSessionStatus.Cancelled, false)]
    public void Approved_verdict_keeps_crash_recovery_until_identity_application(SignaVerificationSessionStatus state, bool expected) =>
        Assert.Equal(expected, BusinessOwnerSignaCoordinationPolicy.RequiresReconciliation(state));

    [Fact]
    public void Approved_provider_verdict_alone_is_not_verified_or_settled()
    {
        var attempt = Verified();
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.SessionBound;
        attempt.VerifiedAtUtc = null;
        attempt.NextReconcileAtUtc = DateTime.UtcNow;
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsIdentityVerified(attempt));
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
    }

    [Fact]
    public void Fully_applied_matched_identity_is_verified_without_changing_KYB_semantics()
    {
        var attempt = Verified();
        Assert.True(BusinessOwnerSignaCoordinationPolicy.IsIdentityVerified(attempt));
        Assert.True(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
        Assert.Equal("IdentityVerified", BusinessOwnerSignaCoordinationPolicy.Stage(attempt));
    }

    [Theory]
    [InlineData("MATCH")]
    [InlineData("PENDING")]
    [InlineData("NOT_PERFORMED")]
    [InlineData(null)]
    public void Approved_provider_status_cannot_verify_without_clear_AML(string? aml)
    {
        var attempt = Verified();
        attempt.AmlStatus = aml;
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsIdentityVerified(attempt));
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
        Assert.Equal("ReviewRequired", BusinessOwnerSignaCoordinationPolicy.Stage(attempt));
    }

    [Fact]
    public void Final_initial_bind_without_reconciliation_cannot_be_retired()
    {
        var attempt = Failed();
        attempt.LastReconciledAtUtc = null;
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
    }

    [Fact]
    public void Late_AML_match_must_have_persisted_parent_case_before_settling()
    {
        var attempt = Failed();
        attempt.AmlStatus = "MATCH";
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
        attempt.ComplianceCaseId = Guid.NewGuid();
        Assert.True(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
    }

    [Fact]
    public void Live_remote_operation_cannot_settle_even_after_terminal_verdict()
    {
        var attempt = Failed();
        attempt.OperationLeaseUntilUtc = DateTime.UtcNow.AddMinutes(1);
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
    }

    [Theory]
    [InlineData("OWNER_IDENTITY_REQUIRES_REVIEW")]
    [InlineData("OWNER_APPROVAL_REQUIRES_REVIEW")]
    [InlineData("OWNER_BINDING_CHANGED")]
    public void Known_terminal_manual_review_is_settled_but_never_identity_approval(string code)
    {
        var attempt = Verified();
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.ReviewRequired;
        attempt.LastErrorCode = code;
        Assert.True(BusinessOwnerSignaCoordinationPolicy.RequiresManualReview(attempt));
        Assert.True(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsIdentityVerified(attempt));
        Assert.Equal("ReviewRequired", BusinessOwnerSignaCoordinationPolicy.Stage(attempt));
    }

    [Fact]
    public void Stale_nonterminal_owner_binding_keeps_polling_for_late_AML()
    {
        var attempt = Failed();
        attempt.SessionStatus = SignaVerificationSessionStatus.InReview;
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.ReviewRequired;
        attempt.LastErrorCode = "OWNER_BINDING_CHANGED";
        attempt.NextReconcileAtUtc = DateTime.UtcNow.AddSeconds(30);
        Assert.False(BusinessOwnerSignaCoordinationPolicy.RequiresManualReview(attempt));
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
    }

    [Fact]
    public void Stale_terminal_parent_binding_can_be_safely_retired_after_observation()
    {
        var attempt = Failed();
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.ReviewRequired;
        attempt.LastErrorCode = "OWNER_BINDING_CHANGED";
        Assert.True(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
    }

    [Fact]
    public void Provider_transport_failure_does_not_settle_as_a_manual_outcome()
    {
        var attempt = Verified();
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.ReviewRequired;
        attempt.LastErrorCode = "OWNER_PROVIDER_RECONCILIATION_PENDING";
        attempt.NextReconcileAtUtc = DateTime.UtcNow;
        Assert.False(BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt));
    }

    [Theory]
    [InlineData(SignaVerificationSessionStatus.Rejected, "Rejected")]
    [InlineData(SignaVerificationSessionStatus.Expired, "Expired")]
    [InlineData(SignaVerificationSessionStatus.Cancelled, "Cancelled")]
    [InlineData(SignaVerificationSessionStatus.AwaitingInput, "AwaitingInput")]
    [InlineData(SignaVerificationSessionStatus.InReview, "InReview")]
    public void User_stage_names_the_owner_session_only(SignaVerificationSessionStatus state, string stage)
    {
        var attempt = Failed();
        attempt.SessionStatus = state;
        Assert.Equal(stage, BusinessOwnerSignaCoordinationPolicy.Stage(attempt));
    }

    [Fact]
    public void Superseding_never_hides_final_rejection_or_AML_history()
    {
        var final = Failed();
        final.IsCurrent = false;
        final.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.Superseded;
        final.RejectionType = "FINAL";
        Assert.False(BusinessOwnerSignaCoordinationPolicy.CanRequest([final]));
        AssertWorkflowFailure("OWNER_FINAL_VERIFICATION_REQUIRES_REVIEW", () => BusinessOwnerSignaCoordinationPolicy.ValidateHistory([final]));
        final.RejectionType = "RETRYABLE";
        final.AmlStatus = "MATCH";
        Assert.False(BusinessOwnerSignaCoordinationPolicy.CanRequest([final]));
        AssertWorkflowFailure("OWNER_FINAL_VERIFICATION_REQUIRES_REVIEW", () => BusinessOwnerSignaCoordinationPolicy.ValidateHistory([final]));
    }

    [Fact]
    public void Retained_current_attempt_does_not_free_owner_for_new_request()
    {
        var attempt = Failed();
        attempt.IsDeleted = true;
        Assert.False(BusinessOwnerSignaCoordinationPolicy.CanRequest([attempt]));
        AssertWorkflowFailure("OWNER_RETAINED_HISTORY_REQUIRES_REVIEW", () => BusinessOwnerSignaCoordinationPolicy.ValidateHistory([attempt]));
    }

    [Fact]
    public void Explicitly_superseded_retryable_attempt_allows_a_fresh_reference()
    {
        var attempt = Failed();
        attempt.IsCurrent = false;
        attempt.RejectionType = "RETRYABLE";
        Assert.True(BusinessOwnerSignaCoordinationPolicy.CanRequest([attempt]));
        BusinessOwnerSignaCoordinationPolicy.ValidateHistory([attempt]);
    }

    [Theory]
    [InlineData("https://id.blaaiz.com/secret")]
    [InlineData("https://support.example/ticket/123?token=secret")]
    [InlineData("id.blaaiz.com/secret")]
    [InlineData("CASE:123")]
    [InlineData("CASE/123")]
    [InlineData("CASE 123")]
    public void Handoff_reference_cannot_store_a_bearer_URL(string reference) =>
        Assert.Throws<InvalidOperationException>(() => BusinessOwnerSignaCoordinationPolicy.ExternalReference(reference));

    [Fact]
    public void Handoff_reference_accepts_an_opaque_support_ticket() =>
        Assert.Equal("CASE-123_ABC.4", BusinessOwnerSignaCoordinationPolicy.ExternalReference(" CASE-123_ABC.4 "));

    [Theory]
    [InlineData("Share https://id.blaaiz.com/secret")]
    [InlineData("verification_link should be retained")]
    [InlineData("access_token=secret")]
    [InlineData("Owner\ncorrection")]
    public void Audit_reason_rejects_links_credentials_and_control_characters(string reason) =>
        Assert.Throws<InvalidOperationException>(() => BusinessOwnerSignaCoordinationPolicy.OperatorReason(reason));

    [Fact]
    public void Legal_sender_identity_changes_invalidate_company_fingerprint()
    {
        var profile = new BusinessProfile { Id = Guid.NewGuid(), BusinessName = "Example Ltd", RegistrationNumber = "RC123", CountryCode = "NG" };
        var original = BusinessOwnerSignaCoordinationPolicy.BusinessFingerprint(profile);
        profile.RegistrationNumber = "RC456";
        Assert.NotEqual(original, BusinessOwnerSignaCoordinationPolicy.BusinessFingerprint(profile));
        profile.RegistrationNumber = "RC123";
        profile.CountryCode = "ng";
        Assert.Equal(original, BusinessOwnerSignaCoordinationPolicy.BusinessFingerprint(profile));
    }

    [Fact]
    public void Launch_and_handoff_diagnostic_strings_never_print_private_content()
    {
        var launch = new BusinessOwnerSignaLaunchDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "https://id.blaaiz.com/private", DateTime.UtcNow);
        Assert.DoesNotContain("private", launch.ToString());
        var handoff = new BusinessOwnerSignaHandoffDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "merchant", "customer", "owner", "reference", [], "HOSTED", "PrivateFirst", "PrivateLast", DateTime.UtcNow, "private@example.com", "NG");
        Assert.DoesNotContain("PrivateFirst", handoff.ToString());
        Assert.DoesNotContain("private@example.com", handoff.ToString());
    }

    private static BusinessOwnerSignaAttempt Verified() => new()
    {
        IsCurrent = true, SessionStatus = SignaVerificationSessionStatus.Approved,
        CoordinationStatus = BusinessOwnerSignaCoordinationStatus.Verified, AmlStatus = "CLEAR",
        CompletedAtUtc = DateTime.UtcNow.AddMinutes(-2), VerifiedAtUtc = DateTime.UtcNow.AddMinutes(-1),
        LastReconciledAtUtc = DateTime.UtcNow.AddMinutes(-1)
    };

    private static BusinessOwnerSignaAttempt Failed() => new()
    {
        IsCurrent = true, SessionStatus = SignaVerificationSessionStatus.Rejected,
        CoordinationStatus = BusinessOwnerSignaCoordinationStatus.Failed,
        AmlStatus = "NOT_PERFORMED", LastReconciledAtUtc = DateTime.UtcNow.AddMinutes(-1)
    };

    private static void AssertWorkflowFailure(string expectedCode, Action action)
    {
        // The production exception is internal. Assert its exact runtime type and code without exposing it publicly for tests.
        var error = Assert.ThrowsAny<InvalidOperationException>(action);
        Assert.Equal("KorridorX.Services.Compliance.SignaWorkflowException", error.GetType().FullName);
        Assert.Equal(expectedCode, error.GetType().GetProperty("Code")?.GetValue(error));
    }
}
