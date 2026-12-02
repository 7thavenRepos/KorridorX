using KorridorX.Models.Enums;
using KorridorX.Models.Transfers;

namespace KorridorX.Services.Compliance;

// The caller supplies a persisted operation, never a browser-selected subject or financial type.
public static class ComplianceDailyLimitTransferPolicy
{
    public static ComplianceDailyLimitSubjectKey Subject(Transfer transfer)
    {
        if (transfer.BusinessCustomerId is { } embedded && embedded != Guid.Empty &&
            transfer.BusinessProfileId is { } tenant && tenant != Guid.Empty && transfer.CustomerProfileId is null)
            return new(ComplianceDailyLimitSubjectType.BusinessCustomer, embedded, tenant);
        if (transfer.BusinessCustomerId is null && transfer.BusinessProfileId is { } business && business != Guid.Empty && transfer.CustomerProfileId is null)
            return new(ComplianceDailyLimitSubjectType.BusinessProfile, business, business);
        if (transfer.BusinessCustomerId is null && transfer.BusinessProfileId is null && transfer.CustomerProfileId is { } customer && customer != Guid.Empty)
            return new(ComplianceDailyLimitSubjectType.CustomerProfile, customer, null);
        throw new InvalidOperationException("The transfer financial subject requires restricted review.");
    }

    public static void ValidatePreparation(ComplianceDailyLimitPreparation? preparation, Transfer transfer)
    {
        if (preparation is null) return;
        if (preparation.OperationType != ComplianceDailyLimitOperationType.Transfer || preparation.OperationId != transfer.Id ||
            preparation.Subject != Subject(transfer) || preparation.SourcePrincipal != transfer.SourceAmount ||
            !string.Equals(preparation.SourceCurrencyCode, transfer.SourceCurrencyCode, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The transfer quote changed while its compliance valuation was being prepared. Request a new quote.");
    }
}
