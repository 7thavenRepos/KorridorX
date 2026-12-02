using KorridorX.Models.Enums;

namespace KorridorX.Dtos.Compliance;

public sealed record DailyLimitCountryOption(string Code, string Name);
public sealed record DailyLimitAssetOption(string Code, string Name, int DecimalPlaces);
public sealed record AdminDailyLimitOptionsDto(bool EnforcementEnabled, DateTime ServerUtc,
    string TimeZoneDataVersion, IReadOnlyList<string> TimeZones,
    IReadOnlyList<DailyLimitCountryOption> Countries, IReadOnlyList<DailyLimitAssetOption> ReferenceCurrencies);
public sealed record AdminJurisdictionDto(Guid Id, string Code, string Name, string CountryCode,
    string TimeZoneId, bool IsActive, long Revision, bool IdentityLocked);
public sealed record SaveDailyJurisdictionRequest(string Code, string Name, string CountryCode,
    string TimeZoneId, bool IsActive, long ExpectedRevision, string Reason);
// Monetary settings travel as invariant decimal strings, avoiding browser rounding.
public sealed record SaveDailyPolicyRequest(Guid JurisdictionId, CustomerType CustomerType,
    string ReferenceCurrencyCode, string DailyLimit, DateOnly EffectiveDate, long ExpectedRevision, string Reason);
public sealed record AdminDailyPolicyDto(Guid Id, Guid JurisdictionId, string JurisdictionName,
    CustomerType CustomerType, int Version, string ReferenceCurrencyCode, string DailyLimit,
    string TimeZoneId, DateTime EffectiveFromUtc, ComplianceDailyLimitPolicyStatus Status,
    DateTime? PublishedAtUtc, long Revision);
public sealed record DailyLimitRevisionRequest(long ExpectedRevision, string Reason);
public sealed record DailyLimitSubjectOption(ComplianceDailyLimitSubjectType SubjectType, Guid SubjectId,
    Guid? TenantBusinessProfileId, string Label, string CountryCode, CustomerType? KnownCustomerType);
public sealed record SaveDailyAssignmentRequest(ComplianceDailyLimitSubjectType SubjectType, Guid SubjectId,
    CustomerType CustomerType, Guid JurisdictionId, bool IsActive, long ExpectedRevision,
    string Reason, string EvidenceReference);
public sealed record AdminDailyAssignmentDto(Guid Id, ComplianceDailyLimitSubjectType SubjectType,
    Guid SubjectId, Guid? TenantBusinessProfileId, CustomerType CustomerType, Guid JurisdictionId,
    string JurisdictionName, bool IsActive, long Revision, string? Reason, string? EvidenceReference,
    DateTime? AssignedAtUtc, Guid? AssignedByUserId);
public sealed record AdminDailyUsageDto(Guid Id, DateOnly UsageDate, string TimeZoneId,
    DateTime WindowStartUtc, DateTime WindowEndUtc, string ReferenceCurrencyCode, string DailyLimit,
    string ReservedAmount, string ConsumedAmount, string RemainingAmount, bool RequiresReview);
public sealed record AdminDailyReviewDto(Guid ReservationId, long Revision,
    ComplianceDailyLimitSubjectType SubjectType, Guid SubjectId, Guid? TenantBusinessProfileId,
    ComplianceDailyLimitOperationType OperationType, Guid OperationId, int AttemptNumber,
    DateOnly UsageDate, string ReferenceCurrencyCode, string ReferenceAmount, DateTime? ReleasedAtUtc,
    DateTime? LateConsumedAtUtc, bool RequiresOperationalReview, DateTime? ResolvedAtUtc,
    Guid? ResolvedByUserId, string? ResolutionReason);
public sealed record ResolveDailyReviewRequest(long ExpectedRevision, string Reason,
    string EvidenceReference, bool FinancialReviewCompleted);
public sealed record AdminVerificationProgressDto(Guid AttemptId, Guid ApplicationId, Guid SubjectId,
    Guid? OwnerId, string SubjectName, string Stage, string? SessionStatus, string? AssociationStatus,
    bool IdentityVerified, long Revision, DateTime? LastReconciledAtUtc, DateTime? CompletedAtUtc);
