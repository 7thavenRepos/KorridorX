using KorridorX.Models.Common;
using KorridorX.Models.Enums;

namespace KorridorX.Models.Compliance;

// A policy lineage is identified by jurisdiction and customer type. Published
// values are retained for historical decisions instead of being overwritten.
public sealed class ComplianceDailyLimitPolicyVersion : AuditableEntity
{
    public Guid JurisdictionId { get; set; }
    public CustomerType CustomerType { get; set; }
    public int Version { get; set; } = 1;
    public string ReferenceCurrencyCode { get; set; } = "";
    public decimal DailyLimit { get; set; }
    public string TimeZoneId { get; set; } = "";
    public DateTime EffectiveFromUtc { get; set; }
    public ComplianceDailyLimitPolicyStatus Status { get; set; } = ComplianceDailyLimitPolicyStatus.Draft;
    public DateTime? PublishedAtUtc { get; set; }
    public Guid? PublishedByUserId { get; set; }
    public long Revision { get; set; } = 1;
}
