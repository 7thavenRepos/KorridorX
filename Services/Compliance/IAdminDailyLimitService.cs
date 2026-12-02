using KorridorX.Dtos.Compliance;
using KorridorX.Infrastructure;
using KorridorX.Models.Enums;

namespace KorridorX.Services.Compliance;

public interface IAdminDailyLimitService
{
    Task<AdminDailyLimitOptionsDto> GetOptionsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<AdminJurisdictionDto>> GetJurisdictionsAsync(CancellationToken ct = default);
    Task<AdminJurisdictionDto> SaveJurisdictionAsync(Guid actorId, Guid? id, SaveDailyJurisdictionRequest request, CancellationToken ct = default);
    Task<PagedResult<AdminDailyPolicyDto>> GetPoliciesAsync(Guid? jurisdictionId, int page, int pageSize, CancellationToken ct = default);
    Task<AdminDailyPolicyDto> SavePolicyAsync(Guid actorId, Guid? id, SaveDailyPolicyRequest request, CancellationToken ct = default);
    Task<AdminDailyPolicyDto> PublishPolicyAsync(Guid actorId, Guid id, DailyLimitRevisionRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<DailyLimitSubjectOption>> SearchSubjectsAsync(ComplianceDailyLimitSubjectType type, string? search, CancellationToken ct = default);
    Task<PagedResult<AdminDailyAssignmentDto>> GetAssignmentsAsync(int page, int pageSize, CancellationToken ct = default);
    Task<IReadOnlyList<AdminDailyAssignmentDto>> GetSubjectAssignmentAsync(ComplianceDailyLimitSubjectType type, Guid subjectId, CancellationToken ct = default);
    Task<AdminDailyAssignmentDto> SaveAssignmentAsync(Guid actorId, SaveDailyAssignmentRequest request, CancellationToken ct = default);
    Task<PagedResult<AdminDailyUsageDto>> GetUsageAsync(ComplianceDailyLimitSubjectType type, Guid subjectId, int page, int pageSize, CancellationToken ct = default);
    Task<PagedResult<AdminDailyReviewDto>> GetReviewsAsync(bool unresolvedOnly, int page, int pageSize, CancellationToken ct = default);
    Task<AdminDailyReviewDto> ResolveReviewAsync(Guid actorId, Guid receiptId, ResolveDailyReviewRequest request, CancellationToken ct = default);
    Task<PagedResult<AdminVerificationProgressDto>> GetVerificationProgressAsync(bool owners, int page, int pageSize, CancellationToken ct = default);
}
