using KorridorX.Models.Common;
using KorridorX.Models.Enums;

namespace KorridorX.Models.Compliance;

// Explicit reviewed assignment, never inferred from device, travel, tenant type,
// metadata or a payer-selected source country. Activation/backfill is separate.
public sealed class ComplianceDailyLimitSubjectAssignment : AuditableEntity
{
    public ComplianceDailyLimitSubjectType SubjectType { get; set; }
    public Guid SubjectId { get; set; }
    public Guid? TenantBusinessProfileId { get; set; }
    public CustomerType CustomerType { get; set; }
    public Guid JurisdictionId { get; set; }
    public bool IsActive { get; set; } = false;
    public Guid? AssignedByUserId { get; set; }
    public DateTime? AssignedAtUtc { get; set; }
    public string? AssignmentReason { get; set; }
    public string? EvidenceReference { get; set; }
    public long Revision { get; set; } = 1;
}
