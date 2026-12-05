using KorridorX.Models.Enums;

namespace KorridorX.Dtos.Compliance;

public sealed record DailyLimitExclusionCustomerDto(ComplianceDailyLimitSubjectType SubjectType,
    Guid SubjectId, Guid? TenantBusinessProfileId, string Name, string? Email, string CountryCode,
    Guid? ExclusionId, bool IsExcluded, long ExclusionRevision);
public sealed record AddDailyLimitExclusionRequest(ComplianceDailyLimitSubjectType SubjectType,
    Guid SubjectId, long ExpectedRevision);
public sealed record RemoveDailyLimitExclusionRequest(long ExpectedRevision);
public sealed record AdminDailyLimitExclusionDto(Guid Id, ComplianceDailyLimitSubjectType SubjectType,
    Guid SubjectId, string Name, string? Email, string CountryCode, bool IsActive, long Revision,
    DateTime CreatedAtUtc, DateTime? LastUpdatedAtUtc);
