using KorridorX.Models.Common;
using KorridorX.Models.Enums;

namespace KorridorX.Models.Compliance;

// Sparse exception list. Customers without a row use the global policy.
// Email is a lookup aid, never the identity of an exclusion.
public sealed class ComplianceDailyLimitExclusion : AuditableEntity
{
    public ComplianceDailyLimitSubjectType SubjectType { get; set; }
    public Guid SubjectId { get; set; }
    public Guid? TenantBusinessProfileId { get; set; }
    public bool IsActive { get; set; } = false;
    public long Revision { get; set; } = 1;
}
