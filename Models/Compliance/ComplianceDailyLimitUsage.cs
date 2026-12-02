using KorridorX.Models.Common;
using KorridorX.Models.Enums;

namespace KorridorX.Models.Compliance;

public sealed class ComplianceDailyLimitUsage : AuditableEntity
{
    public ComplianceDailyLimitSubjectType SubjectType { get; set; }
    public Guid SubjectId { get; set; }
    public Guid? TenantBusinessProfileId { get; set; }
    public CustomerType CustomerType { get; set; }

    public DateOnly UsageDate { get; set; }
    public DateTime WindowStartUtc { get; set; }
    public DateTime WindowEndUtc { get; set; }
    public Guid JurisdictionId { get; set; }
    public string TimeZoneId { get; set; } = "";
    public string ReferenceCurrencyCode { get; set; } = "";
    public Guid OpeningPolicyVersionId { get; set; }

    public decimal ReservedAmount { get; set; }
    public decimal ConsumedAmount { get; set; }
    public long Revision { get; set; } = 1;
}
