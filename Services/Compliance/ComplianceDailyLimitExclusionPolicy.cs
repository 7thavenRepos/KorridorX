using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Models.Compliance;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Compliance;

internal static class ComplianceDailyLimitExclusionPolicy
{
    internal static async Task<ComplianceDailyLimitExclusion?> ActiveAsync(AppDbContext db,
        ComplianceDailyLimitSubjectKey subject, bool locked, CancellationToken ct)
    {
        var query = locked ? db.ComplianceDailyLimitExclusions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceDailyLimitExclusions\" WHERE \"SubjectType\"={(int)subject.SubjectType} AND \"SubjectId\"={subject.SubjectId} FOR SHARE") : db.ComplianceDailyLimitExclusions;
        var row = await query.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x =>
            x.SubjectType == subject.SubjectType && x.SubjectId == subject.SubjectId, ct);
        if (row is null || row.IsDeleted || !row.IsActive) return null;
        if (row.TenantBusinessProfileId != subject.TenantBusinessProfileId || row.CreatedByUserId is null || row.CreatedByUserId == Guid.Empty)
            throw new ComplianceLimitExceededException("DAILY_LIMIT_EXCLUSION_REQUIRES_REVIEW", "The daily-limit exclusion needs review. Contact support.");
        return row;
    }
}
