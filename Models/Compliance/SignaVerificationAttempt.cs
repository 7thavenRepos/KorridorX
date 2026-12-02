using KorridorX.Models.Common;
using KorridorX.Models.Enums;

namespace KorridorX.Models.Compliance;

public sealed class SignaVerificationAttempt : AuditableEntity
{
    public Guid KycApplicationId { get; set; }
    public Guid CustomerProfileId { get; set; }
    public Guid? ProviderCustomerMappingId { get; set; }
    public Guid? ComplianceCaseId { get; set; }
    public ProviderCode ProviderCode { get; set; } = ProviderCode.Blaaiz;
    public string? ProviderCustomerId { get; set; }
    public string ConnectionFingerprint { get; set; } = "";
    public string? ProviderBusinessId { get; set; }
    public string? ProviderSessionId { get; set; }
    public string CustomerReference { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public int AttemptNumber { get; set; } = 1;
    public bool IsCurrent { get; set; } = true;

    // Store the exact approved create contract for same-key recovery. These
    // values are immutable after the attempt has been durably created.
    public string RequirementsJson { get; set; } = "[]";
    public string CreateRequestJson { get; set; } = "{}";
    public string CreateRequestFingerprint { get; set; } = "";
    public SignaVerificationSessionStatus SessionStatus { get; set; } = SignaVerificationSessionStatus.Creating;
    public SignaCustomerAssociationStatus AssociationStatus { get; set; } = SignaCustomerAssociationStatus.NotStarted;

    public DateTime? SessionCreatedAtUtc { get; set; }
    public DateTime? SessionExpiresAtUtc { get; set; }
    public DateTime? VerificationLinkExpiresAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public DateTime? LastReconciledAtUtc { get; set; }
    public DateTime? NextReconcileAtUtc { get; set; }
    public DateTime? LastProviderEventAtUtc { get; set; }
    public DateTime? AssociationStartedAtUtc { get; set; }
    public DateTime? AssociatedAtUtc { get; set; }
    public string? RejectionType { get; set; }
    public string? SafeRejectionReason { get; set; }

    // Restricted compliance evidence; never copy match categories into a
    // customer-facing DTO or ordinary application log.
    public string? AmlStatus { get; set; }
    public string AmlMatchTypesJson { get; set; } = "[]";
    public string? LastErrorCode { get; set; }
    public string? SafeLastError { get; set; }
    public int RetryCount { get; set; }

    // Conditional claims use all three fields and Revision. No hosted URL or
    // bearer token is persisted; only its expiry can be retained above.
    public Guid? OperationLeaseOwner { get; set; }
    public DateTime? OperationLeaseUntilUtc { get; set; }
    public string? OperationLeasePurpose { get; set; }
    public long Revision { get; set; } = 1;
}
