using KorridorX.Models.Common;
using KorridorX.Models.Enums;

namespace KorridorX.Models.Compliance;

// One row records one accepted operation attempt. Its valuation remains frozen
// when rates, configuration or the operation's eventual settlement date change.
public sealed class ComplianceDailyLimitReservation : AuditableEntity
{
    public Guid UsageId { get; set; }
    public Guid PolicyVersionId { get; set; }
    public ComplianceDailyLimitOperationType OperationType { get; set; }
    public Guid OperationId { get; set; }
    public int AttemptNumber { get; set; } = 1;

    public string SourceCurrencyCode { get; set; } = "";
    public decimal SourcePrincipal { get; set; }
    public string ReferenceCurrencyCode { get; set; } = "";
    public decimal ReferenceAmount { get; set; }
    public decimal FxRate { get; set; }
    public Guid? FxRateObservationId { get; set; }
    public DateTime? FxObservedAtUtc { get; set; }
    public string FxRateSource { get; set; } = "";

    public DateTime AcceptedAtUtc { get; set; }
    public Guid? ExclusionId { get; set; }
    public long? ExclusionRevision { get; set; }
    public ComplianceDailyLimitReservationStatus Status { get; set; } = ComplianceDailyLimitReservationStatus.Reserved;
    public DateTime? ConsumedAtUtc { get; set; }
    public DateTime? ReleasedAtUtc { get; set; }
    public string? ReleaseReason { get; set; }
    // A late authoritative success retains release history and restores actual
    // spend to the original day exactly once, even if a later retry exists.
    public DateTime? LateConsumedAtUtc { get; set; }
    public bool RequiresOperationalReview { get; set; } = false;
    public DateTime? OperationalReviewResolvedAtUtc { get; set; }
    public Guid? OperationalReviewResolvedByUserId { get; set; }
    public string? OperationalReviewResolutionReason { get; set; }
    public long Revision { get; set; } = 1;
}
