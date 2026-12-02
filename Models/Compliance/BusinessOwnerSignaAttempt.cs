using KorridorX.Models.Common;
using KorridorX.Models.Enums;

namespace KorridorX.Models.Compliance;

public sealed class BusinessOwnerSignaAttempt : AuditableEntity
{
    public Guid BusinessKybApplicationId { get; set; }
    public Guid BusinessProfileId { get; set; }
    public Guid BusinessBeneficialOwnerId { get; set; }
    public Guid ProviderCustomerMappingId { get; set; }
    public Guid? ComplianceCaseId { get; set; }
    public ProviderCode ProviderCode { get; set; } = ProviderCode.Blaaiz;

    // These identify the existing company/owner KYB context. They are not an
    // individual payment-customer association or permission to transact.
    public string ProviderCustomerId { get; set; } = "";
    public string ProviderOwnerId { get; set; } = "";
    public string OriginalOwnerProviderStatus { get; set; } = "";
    public string ConnectionFingerprint { get; set; } = "";
    public string ProviderBusinessId { get; set; } = "";
    public string CustomerReference { get; set; } = "";
    public int AttemptNumber { get; set; } = 1;
    public bool IsCurrent { get; set; } = true;

    // Captured facts and required checks cannot change on an existing attempt.
    // The document digest is a per-attempt HMAC, with its random key protected
    // by Data Protection. No plaintext document number or shared hash is stored.
    public string OwnerSnapshotFingerprint { get; set; } = "";
    public string BusinessSnapshotFingerprint { get; set; } = "";
    public string FullDocumentHash { get; set; } = "";
    public string ProtectedDocumentHashKey { get; set; } = "";
    public string RequirementsJson { get; set; } = "[]";

    // Blaaiz initiates the owner session; an operator binds an inspected session
    // before provider reconciliation can apply an identity outcome.
    public string? ProviderSessionId { get; set; }
    public SignaVerificationSessionStatus? SessionStatus { get; set; }
    public BusinessOwnerSignaCoordinationStatus CoordinationStatus { get; set; } =
        BusinessOwnerSignaCoordinationStatus.AwaitingProviderSession;

    public Guid? HandoffPreparedByUserId { get; set; }
    public DateTime? HandoffPreparedAtUtc { get; set; }
    public string? HandoffPreparationReason { get; set; }
    public Guid? HandoffRecordedByUserId { get; set; }
    public DateTime? HandoffRecordedAtUtc { get; set; }
    public string? HandoffReference { get; set; }
    public string? HandoffReason { get; set; }
    public Guid? BoundByUserId { get; set; }
    public DateTime? BoundAtUtc { get; set; }
    public string? BindReason { get; set; }
    public Guid? SupersededByUserId { get; set; }
    public DateTime? SupersededAtUtc { get; set; }
    public string? SupersedeReason { get; set; }

    public DateTime? SessionCreatedAtUtc { get; set; }
    public DateTime? SessionExpiresAtUtc { get; set; }
    public DateTime? VerificationLinkExpiresAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public DateTime? VerifiedAtUtc { get; set; }
    public DateTime? LastReconciledAtUtc { get; set; }
    public DateTime? NextReconcileAtUtc { get; set; }
    public DateTime? LastProviderEventAtUtc { get; set; }

    // Restricted compliance evidence; excluded from business-facing DTOs/logs.
    public string? RejectionType { get; set; }
    public string? SafeRejectionReason { get; set; }
    public string? AmlStatus { get; set; }
    public string AmlMatchTypesJson { get; set; } = "[]";
    public string? LastErrorCode { get; set; }
    public string? SafeLastError { get; set; }
    public int RetryCount { get; set; }

    // A durable conditional claim covers remote work without holding a database
    // transaction open. Only bearer-link expiry is stored, never a link/token.
    public Guid? OperationLeaseOwner { get; set; }
    public DateTime? OperationLeaseUntilUtc { get; set; }
    public string? OperationLeasePurpose { get; set; }
    public long Revision { get; set; } = 1;
}
