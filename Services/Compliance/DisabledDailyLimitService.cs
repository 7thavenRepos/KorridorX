using KorridorX.Models.Enums;

namespace KorridorX.Services.Compliance;

// Compatibility for existing direct service construction. Runtime composition
// explicitly supplies the real scoped engine; HTTP callers cannot select this.
internal sealed class DisabledDailyLimitService : IComplianceDailyLimitService
{
    internal static IComplianceDailyLimitService Instance { get; } = new DisabledDailyLimitService();
    public bool IsEnabled => false;
    public Task<ComplianceDailyLimitPreparation?> PrepareAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitOperationType operationType, Guid operationId, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default) => Task.FromResult<ComplianceDailyLimitPreparation?>(null);
    public Task<ComplianceDailyLimitPreparation?> PrepareRetryAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitOperationType operationType, Guid operationId, Guid expectedReleasedReservationId,
        string sourceCurrencyCode, decimal sourcePrincipal, CancellationToken ct = default) => Task.FromResult<ComplianceDailyLimitPreparation?>(null);
    public Task<ComplianceDailyLimitReservationReceipt?> ReserveAsync(ComplianceDailyLimitPreparation? preparation,
        Guid? actorId = null, CancellationToken ct = default) => Task.FromResult<ComplianceDailyLimitReservationReceipt?>(null);
    public Task<ComplianceDailyLimitReservationReceipt?> EnsureReservedAsync(ComplianceDailyLimitOperationType operationType,
        Guid operationId, ComplianceDailyLimitSubjectKey subject, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default) => Task.FromResult<ComplianceDailyLimitReservationReceipt?>(null);
    public Task<ComplianceDailyLimitReservationReceipt?> FindReservationAsync(ComplianceDailyLimitOperationType operationType,
        Guid operationId, ComplianceDailyLimitSubjectKey subject, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default) => Task.FromResult<ComplianceDailyLimitReservationReceipt?>(null);
    public Task<ComplianceDailyLimitConsumptionResult> ConsumeAsync(Guid reservationId,
        Guid? actorId = null, CancellationToken ct = default) => Task.FromResult(new ComplianceDailyLimitConsumptionResult(null, false, false));
    public Task ReleaseAsync(Guid reservationId, string reason, Guid? actorId = null, CancellationToken ct = default) => Task.CompletedTask;
}
