using KorridorX.Models.Enums;

namespace KorridorX.Services.Compliance;

public sealed record ComplianceDailyLimitSubjectKey(
    ComplianceDailyLimitSubjectType SubjectType, Guid SubjectId, Guid? TenantBusinessProfileId);

public sealed record ComplianceDailyLimitValuation(
    string SourceCurrencyCode, string ReferenceCurrencyCode, decimal Rate,
    Guid? ObservationId, DateTime? ObservedAtUtc, string RateSource);

public interface IComplianceDailyLimitValuationProvider
{
    Task<ComplianceDailyLimitValuation> GetAsync(string source, string reference, DateTime utcNow, CancellationToken ct = default);
    Task ValidateAsync(ComplianceDailyLimitValuation valuation, DateTime utcNow, CancellationToken ct = default);
}

// Preparation is revalidated against authoritative persisted records under the
// caller's transaction. It is a plan, not an authorisation or trusted DTO input.
public sealed record ComplianceDailyLimitPreparation(
    ComplianceDailyLimitSubjectKey Subject,
    ComplianceDailyLimitOperationType OperationType,
    Guid OperationId,
    string SourceCurrencyCode,
    decimal SourcePrincipal,
    Guid JurisdictionId,
    long JurisdictionRevision,
    Guid PolicyVersionId,
    long PolicyRevision,
    ComplianceDailyLimitWindow Window,
    ComplianceDailyLimitValuation Valuation,
    Guid? ExistingReservationId = null,
    Guid? ExpectedReleasedReservationId = null,
    Guid? ExclusionId = null,
    long? ExclusionRevision = null);

public sealed record ComplianceDailyLimitReservationReceipt(
    Guid ReservationId, Guid UsageId, ComplianceDailyLimitOperationType OperationType,
    Guid OperationId, int AttemptNumber, ComplianceDailyLimitReservationStatus Status,
    DateOnly UsageDate, decimal ReferenceAmount, string ReferenceCurrencyCode)
{
    public Guid Id => ReservationId;
}

public sealed record ComplianceDailyLimitConsumptionResult(
    ComplianceDailyLimitReservationReceipt? Receipt, bool RequiresOperationalReview,
    bool RestoredReleasedExposure);

public interface IComplianceDailyLimitService
{
    bool IsEnabled { get; }
    Task<ComplianceDailyLimitPreparation?> PrepareAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitOperationType operationType, Guid operationId, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default);
    Task<ComplianceDailyLimitPreparation?> PrepareRetryAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitOperationType operationType, Guid operationId, Guid expectedReleasedReservationId,
        string sourceCurrencyCode, decimal sourcePrincipal, CancellationToken ct = default);
    Task<ComplianceDailyLimitReservationReceipt?> ReserveAsync(ComplianceDailyLimitPreparation? preparation,
        Guid? actorId = null, CancellationToken ct = default);
    Task<ComplianceDailyLimitReservationReceipt?> EnsureReservedAsync(ComplianceDailyLimitOperationType operationType,
        Guid operationId, ComplianceDailyLimitSubjectKey subject, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default);
    Task<ComplianceDailyLimitReservationReceipt?> FindReservationAsync(ComplianceDailyLimitOperationType operationType,
        Guid operationId, ComplianceDailyLimitSubjectKey subject, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default);
    Task<ComplianceDailyLimitConsumptionResult> ConsumeAsync(Guid reservationId,
        Guid? actorId = null, CancellationToken ct = default);
    Task ReleaseAsync(Guid reservationId, string reason, Guid? actorId = null, CancellationToken ct = default);
}
