namespace KorridorX.Dtos.Compliance;
// Display snapshot only: never a permission to send or a source-currency quote.
public sealed record CustomerDailyBudgetDto(bool EnforcementEnabled, string Status, string Message,
    DateTime ServerUtc, string TimeZoneDataVersion, string Scope, string? ReferenceCurrencyCode = null,
    string? DailyLimit = null, string? ConsumedAmount = null, string? ReservedAmount = null,
    string? RemainingAmount = null, DateOnly? UsageDate = null, string? TimeZoneId = null,
    DateTime? WindowStartUtc = null, DateTime? ResetAtUtc = null, int? PolicyVersion = null)
{
    public bool IsExcluded { get; init; }
}
