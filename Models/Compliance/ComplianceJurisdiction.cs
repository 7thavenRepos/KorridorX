using KorridorX.Models.Common;

namespace KorridorX.Models.Compliance;

public sealed class ComplianceJurisdiction : AuditableEntity
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string CountryCode { get; set; } = "";
    public string TimeZoneId { get; set; } = "";

    // This foundation does not activate enforcement or assign existing customers.
    public bool IsActive { get; set; } = false;
    public long Revision { get; set; } = 1;
}
