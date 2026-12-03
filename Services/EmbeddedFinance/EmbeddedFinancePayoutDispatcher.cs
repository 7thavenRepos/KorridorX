using System.Text.Json;
using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Models.BusinessBeneficiaries;
using KorridorX.Models.EmbeddedFinance;
using KorridorX.Models.Enums;
using KorridorX.Models.Payments;
using KorridorX.Models.Providers;
using KorridorX.Providers.Remittance;
using KorridorX.Services.Compliance;
using KorridorX.Services.Payments;
using KorridorX.Services.Providers;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.EmbeddedFinance;

// One committed attempt is the irreversible submission boundary. A pending or
// unknown attempt is reconciled; this coordinator never retries its POST.
public sealed class EmbeddedFinancePayoutDispatcher(
    AppDbContext db,
    IRemittanceProvider provider,
    IPayoutStatusService payoutStatus,
    IEmbeddedPayoutSettlementService settlement,
    IProviderWalletResolver wallets,
    IComplianceDailyLimitService dailyLimits,
    IOutboundFundsRestrictionService? restrictions = null,
    ILogger<EmbeddedFinancePayoutDispatcher>? logger = null) : IEmbeddedFinancePayoutDispatcher
{
    public async Task<int> DispatchPendingAsync(int batchSize, CancellationToken ct = default)
    {
        // Only newly budgeted instructions enter background dispatch. Turning
        // this worker on cannot revive legacy payouts accepted with the gate off.
        var ids = await (from payout in db.Payouts.AsNoTracking()
                         join reservation in db.ComplianceDailyLimitReservations.AsNoTracking()
                             on payout.Id equals reservation.OperationId
                         where !payout.IsDeleted && payout.TransferId == null &&
                             payout.Purpose == PaymentOperationPurpose.Withdrawal &&
                             payout.ContextEntityType == nameof(BusinessCustomer) &&
                             payout.Status == PayoutStatus.Pending && payout.ProviderPayoutId == null &&
                             !payout.Attempts.Any() &&
                             reservation.OperationType == ComplianceDailyLimitOperationType.EmbeddedPayout &&
                             reservation.Status == ComplianceDailyLimitReservationStatus.Reserved &&
                             !reservation.IsDeleted && !reservation.RequiresOperationalReview
                         orderby payout.LastUpdatedAt ?? payout.CreatedAt, payout.Id
                         select payout.Id).Take(Math.Clamp(batchSize, 1, 100)).ToListAsync(ct);
        var claimed = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { if (await DispatchAsync(id, ct)) claimed++; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger?.LogWarning("Embedded payout {PayoutId} was not dispatched: {ErrorType}", id, exception.GetType().Name);
                db.ChangeTracker.Clear();
                // Rotate only an untouched, unsubmitted denial. Existing
                // attempts/unknown outcomes never become queue retry candidates.
                var checkedAt = DateTime.UtcNow;
                await db.Payouts.Where(x => x.Id == id && x.Status == PayoutStatus.Pending &&
                        x.ProviderPayoutId == null && !x.Attempts.Any())
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.LastUpdatedAt, checkedAt), ct);
            }
        }
        return claimed;
    }

    public async Task<bool> DispatchAsync(Guid payoutId, CancellationToken ct = default)
    {
        var receiptId = await db.ComplianceDailyLimitReservations.AsNoTracking()
            .Where(x => x.OperationType == ComplianceDailyLimitOperationType.EmbeddedPayout &&
                x.OperationId == payoutId && x.Status == ComplianceDailyLimitReservationStatus.Reserved &&
                !x.IsDeleted && !x.RequiresOperationalReview)
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (receiptId is null) return false;
        return await DispatchCoreAsync(payoutId, receiptId, false, null, ct);
    }

    // Only the API acceptance service calls this immediately after its commit.
    // A null receipt is compatible with disabled enforcement, never a worker bypass.
    internal Task<bool> DispatchCreatedAsync(Guid payoutId, Guid? acceptedReceiptId,
        string? note, CancellationToken ct = default) =>
        DispatchCoreAsync(payoutId, acceptedReceiptId, true, note, ct);

    private async Task<bool> DispatchCoreAsync(Guid payoutId, Guid? expectedReceiptId,
        bool justAccepted, string? note, CancellationToken ct)
    {
        if (expectedReceiptId is null && (!justAccepted || dailyLimits.IsEnabled))
            throw new InvalidOperationException("The embedded payout has no accepted daily-capacity receipt.");
        var snapshot = await db.Payouts.AsNoTracking().Include(x => x.Attempts)
            .SingleOrDefaultAsync(x => x.Id == payoutId && !x.IsDeleted, ct);
        if (snapshot is null || !CanClaim(snapshot)) return false;
        var plan = await BuildPlanAsync(snapshot, null, note, ct);
        if (restrictions is not null)
            await restrictions.EnsureBusinessCustomerOutboundAllowedAsync(plan.Subject.SubjectId,
                "embedded_finance_payout_provider_dispatch", ct);
        var walletId = await wallets.SelectAsync("Payout", snapshot.Id, provider.ProviderName,
            snapshot.CurrencyCode, null, ProviderWalletResolver.Payout, false, ct);
        if (string.IsNullOrWhiteSpace(walletId))
            throw new InvalidOperationException("A verified provider payout wallet is required before claiming the payout.");
        plan = await BuildPlanAsync(snapshot, walletId, note, ct);

        Payout payout;
        PayoutAttempt attempt;
        await using (var claim = await db.Database.BeginTransactionAsync(ct))
        {
            // Global order: subject -> operation -> payout -> wallet. The
            // provider is never called while this transaction is open.
            var receipt = await dailyLimits.EnsureReservedAsync(ComplianceDailyLimitOperationType.EmbeddedPayout,
                snapshot.Id, plan.Subject, snapshot.CurrencyCode, snapshot.Amount, ct);
            if (receipt?.ReservationId != expectedReceiptId || receipt is not null &&
                (receipt.OperationType != ComplianceDailyLimitOperationType.EmbeddedPayout ||
                 receipt.OperationId != snapshot.Id || receipt.AttemptNumber != 1))
                throw new InvalidOperationException("The embedded payout capacity binding changed before dispatch.");
            payout = await db.Payouts.FromSqlInterpolated(
                    $"SELECT * FROM \"Payouts\" WHERE \"Id\" = {snapshot.Id} FOR UPDATE")
                .Include(x => x.Attempts).SingleAsync(ct);
            await db.Entry(payout).ReloadAsync(ct);
            if (!CanClaim(payout))
            {
                await claim.CommitAsync(ct);
                return false;
            }
            if (!SameInstruction(snapshot, payout))
                throw new InvalidOperationException("The accepted embedded payout changed before dispatch.");
            var fresh = await BuildPlanAsync(payout, walletId, note, ct);
            if (fresh.Subject != plan.Subject || fresh.Request != plan.Request)
                throw new InvalidOperationException("The verified payout destination or customer changed before dispatch.");
            if (restrictions is not null)
                await restrictions.EnsureBusinessCustomerOutboundAllowedAsync(plan.Subject.SubjectId,
                    "embedded_finance_payout_provider_claim", ct);
            var lockedAccount = await db.FinancialAccounts.FromSqlInterpolated(
                $"SELECT * FROM \"FinancialAccounts\" WHERE \"Id\" = {payout.FinancialAccountId} FOR UPDATE").SingleAsync(ct);
            await db.Entry(lockedAccount).ReloadAsync(ct);
            if (lockedAccount.IsDeleted || lockedAccount.Status != FinancialAccountStatus.Active ||
                lockedAccount.AccountType != FinancialAccountType.Customer ||
                lockedAccount.OwnerType != FinancialAccountOwnerType.BusinessCustomer ||
                lockedAccount.OwnerId != plan.Subject.SubjectId || lockedAccount.AssetCode != payout.CurrencyCode)
                throw new InvalidOperationException("The embedded payout source wallet changed before the provider claim.");
            var held = await db.FinancialReservations.AsNoTracking().SingleOrDefaultAsync(x =>
                x.RelatedEntityType == nameof(Payout) && x.RelatedEntityId == payout.Id &&
                x.FinancialAccountId == payout.FinancialAccountId && x.Type == FinancialReservationType.Withdrawal &&
                x.Status == FinancialReservationStatus.Active && !x.IsDeleted, ct);
            if (held is null || held.Amount != payout.Amount || held.CapturedAmount != 0m || held.ReleasedAmount != 0m)
                throw new InvalidOperationException("The embedded payout financial hold is not wholly reserved.");
            attempt = new PayoutAttempt
            {
                PayoutId = payout.Id, Payout = payout,
                ComplianceDailyLimitReservationId = receipt?.ReservationId,
                AttemptedAt = DateTime.UtcNow, Status = ProviderRequestStatus.Pending,
                RequestPayloadJson = JsonSerializer.Serialize(new
                {
                    payout.Id, payout.CurrencyCode, payout.Amount,
                    DailyLimitReservationId = receipt?.ReservationId,
                    MerchantReference = MerchantReference(payout.Id), Outcome = "CLAIMED"
                })
            };
            payout.Attempts.Add(attempt);
            db.PayoutAttempts.Add(attempt);
            payout.Status = PayoutStatus.Initiated;
            payout.InitiatedAt = DateTime.UtcNow;
            payout.FailureReason = null;
            await db.SaveChangesAsync(ct);
            await claim.CommitAsync(ct);
        }

        Guid? responseLogId = null;
        try
        {
            // Recheck after the durable claim and immediately before the POST.
            // A restriction may have been added while the claim was committing.
            if (restrictions is not null)
                await restrictions.EnsureBusinessCustomerOutboundAllowedAsync(plan.Subject.SubjectId,
                    "embedded_finance_payout_provider_dispatch", ct);
            var result = await provider.InitiatePayoutAsync(plan.Request!, ct);
            responseLogId = result.ProviderRequestLogId;
            if (string.IsNullOrWhiteSpace(result.ProviderTransactionId) || result.ProviderRequestLogId == Guid.Empty ||
                !string.Equals(result.CurrencyCode, payout.CurrencyCode, StringComparison.OrdinalIgnoreCase) ||
                result.Amount != payout.Amount)
                throw new InvalidOperationException("The provider payout response did not match the accepted instruction.");
            await using var outcome = await db.Database.BeginTransactionAsync(ct);
            var status = MapStatus(result.ProviderStatus);
            var changed = await payoutStatus.ApplyTransitionAsync(payout, status,
                new PayoutStatusTransitionContext("EmbeddedApi",
                    status == PayoutStatus.Failed ? "Provider confirmed payout rejection." : "Provider returned the payout outcome.",
                    ProviderPayoutId: result.ProviderTransactionId, ProviderReference: result.ProviderReference,
                    InteracQuestion: result.InteracQuestion, InteracAnswer: result.InteracAnswer,
                    ProviderRequestId: result.ProviderRequestLogId.ToString("D"), ProviderResponseId: result.ProviderTransactionId,
                    RequestPayloadJson: attempt.RequestPayloadJson, ResponsePayloadJson: result.RawResponseJson,
                    OccurredAt: result.ProviderCreatedAt,
                    IsAuthoritativeProviderOutcome: status is PayoutStatus.Successful or PayoutStatus.Failed or PayoutStatus.Reversed),
                attempt, ct);
            await UpsertProviderTransactionAsync(payout, result, ct);
            _ = await db.FinancialAccounts.FromSqlInterpolated(
                $"SELECT * FROM \"FinancialAccounts\" WHERE \"Id\" = {payout.FinancialAccountId} FOR UPDATE").SingleAsync(ct);
            await settlement.ApplyStatusEffectAsync(payout, changed, ct);
            await db.SaveChangesAsync(ct);
            await outcome.CommitAsync(ct);
        }
        catch (Exception exception)
        {
            // A POST may have reached the provider even on cancellation, 422,
            // malformed response or a failed local commit. Never fail/release it
            // from an exception, and never create a second attempt automatically.
            await MarkUnknownAsync(payout.Id, attempt.Id,
                responseLogId ?? (exception as ProviderIntegrationException)?.RequestLogId, CancellationToken.None);
            logger?.LogWarning("Embedded payout {PayoutId} requires provider reconciliation: {ErrorType}",
                payout.Id, exception.GetType().Name);
            if (exception is OperationCanceledException && ct.IsCancellationRequested) throw;
        }
        return true;
    }

    private async Task<DispatchPlan> BuildPlanAsync(Payout payout, string? walletId, string? note, CancellationToken ct)
    {
        if (payout.ContextEntityId is not Guid customerId || payout.FinancialAccountId is not Guid accountId ||
            payout.RelatedEntityId is not Guid destinationId || payout.RelatedEntityType != nameof(BusinessBeneficiaryBankAccount) ||
            !string.Equals(payout.ProviderCode, provider.ProviderName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The embedded payout ownership snapshot is incomplete.");
        var customer = await db.BusinessCustomers.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == customerId && !x.IsDeleted && x.Status == BusinessCustomerStatus.Active, ct)
            ?? throw new InvalidOperationException("The embedded payout customer is inactive.");
        var account = await db.FinancialAccounts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == accountId && !x.IsDeleted && x.Status == FinancialAccountStatus.Active &&
            x.AccountType == FinancialAccountType.Customer && x.OwnerType == FinancialAccountOwnerType.BusinessCustomer &&
            x.OwnerId == customerId && x.AssetCode == payout.CurrencyCode, ct)
            ?? throw new InvalidOperationException("The embedded payout source wallet is ineligible.");
        if (!await db.CollectionAccounts.AsNoTracking().AnyAsync(x => x.FinancialAccountId == account.Id &&
                x.BusinessCustomerId == customerId && x.BusinessProfileId == customer.BusinessProfileId &&
                x.AssetCode == payout.CurrencyCode && x.Status == CollectionAccountStatus.Active && !x.IsDeleted, ct))
            throw new InvalidOperationException("The embedded payout collection account is inactive.");
        var bank = await db.BusinessBeneficiaryBankAccounts.AsNoTracking().Include(x => x.BusinessBeneficiary)
            .SingleOrDefaultAsync(x => x.Id == destinationId && !x.IsDeleted && x.IsActive &&
                x.BusinessBeneficiary.BusinessProfileId == customer.BusinessProfileId &&
                x.BusinessBeneficiary.IsActive && !x.BusinessBeneficiary.IsDeleted &&
                x.CurrencyCode == payout.CurrencyCode, ct)
            ?? throw new InvalidOperationException("The embedded payout beneficiary is ineligible.");
        var customers = await db.ProviderCustomers.AsNoTracking().Where(x => x.BusinessCustomerId == customerId &&
            x.ProviderCode == provider.ProviderCode && !x.IsDeleted).ToListAsync(ct);
        if (customers.Count != 1 || string.IsNullOrWhiteSpace(customers[0].ProviderCustomerId) ||
            customers[0].CustomerProfileId is not null ||
            customers[0].BusinessProfileId is Guid mappedBusiness && mappedBusiness != customer.BusinessProfileId ||
            !string.Equals(customers[0].ProviderStatus?.Trim(), "VERIFIED", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The embedded payout customer requires provider verification.");
        var destination = await db.PayoutDestinationProviderMappings.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DestinationType == PayoutDestinationType.BusinessBeneficiaryBankAccount && x.DestinationId == bank.Id &&
            x.ProviderCode == provider.ProviderCode && x.IsActive && !x.IsDeleted, ct);
        EmbeddedFinancePayoutService.ValidateDestination(payout.PaymentMethod, bank, destination);
        if (payout.PaymentMethod != EmbeddedFinancePayoutService.ResolvePayoutMethod(payout.CurrencyCode))
            throw new InvalidOperationException("The embedded payout method does not match its currency.");
        var subject = new ComplianceDailyLimitSubjectKey(ComplianceDailyLimitSubjectType.BusinessCustomer,
            customer.Id, customer.BusinessProfileId);
        if (walletId is null) return new(subject, null);
        var names = EmbeddedFinancePayoutService.SplitName(bank.BusinessBeneficiary.Name);
        var beneficiary = bank.BusinessBeneficiary;
        var request = new RemittancePayoutRequest(null, payout.Id, payout.PaymentMethod, payout.Amount,
            payout.CurrencyCode, payout.CurrencyCode, customers[0].ProviderCustomerId, walletId,
            string.IsNullOrWhiteSpace(beneficiary.ContactFirstName) ? names.FirstName : beneficiary.ContactFirstName.Trim(),
            string.IsNullOrWhiteSpace(beneficiary.ContactLastName) ? names.LastName : beneficiary.ContactLastName.Trim(),
            beneficiary.Email, beneficiary.PhoneNumber, destination?.ProviderBankId ?? bank.ProviderBankId,
            bank.BankName, destination?.ProviderVerifiedAccountName ?? bank.ProviderVerifiedAccountName ?? bank.AccountName,
            bank.AccountNumber, bank.RoutingNumber, bank.SortCode, bank.Iban, bank.SwiftBic,
            note ?? "KorridorX embedded payout", MerchantReference: MerchantReference(payout.Id));
        return new(subject, request);
    }

    private async Task MarkUnknownAsync(Guid payoutId, Guid attemptId, Guid? requestLogId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var payout = await db.Payouts.FromSqlInterpolated(
            $"SELECT * FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE").SingleAsync(ct);
        var attempt = await db.PayoutAttempts.SingleAsync(x => x.Id == attemptId && x.PayoutId == payoutId, ct);
        if (payout.Status is not (PayoutStatus.Successful or PayoutStatus.Failed or PayoutStatus.Reversed))
        {
            payout.FailureReason = "Provider submission outcome is unknown; restricted reconciliation required.";
            payout.LastUpdatedAt = DateTime.UtcNow;
            attempt.ProviderRequestId ??= requestLogId?.ToString("D");
            attempt.ErrorMessage = "Provider outcome is unconfirmed. The original holds remain reserved.";
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    private async Task UpsertProviderTransactionAsync(Payout payout, RemittancePayoutResult result, CancellationToken ct)
    {
        var row = await db.ProviderTransactions.SingleOrDefaultAsync(x =>
            x.ProviderCode == provider.ProviderCode && x.ProviderTransactionId == result.ProviderTransactionId, ct);
        if (row is not null && row.PayoutId is Guid other && other != payout.Id)
            throw new InvalidOperationException("The provider transaction is associated with a different payout.");
        if (row is null)
        {
            row = new ProviderTransaction { ProviderCode = provider.ProviderCode,
                ProviderTransactionId = result.ProviderTransactionId, TransactionType = "payout" };
            db.ProviderTransactions.Add(row);
        }
        row.PayoutId = payout.Id; row.ProviderReference = result.ProviderReference;
        row.ProviderStatus = result.ProviderStatus; row.CurrencyCode = result.CurrencyCode; row.Amount = result.Amount;
        row.RawPayloadJson = result.RawResponseJson; row.ProviderCreatedAt = result.ProviderCreatedAt;
        row.LastSyncedAt = DateTime.UtcNow; row.LastUpdatedAt = DateTime.UtcNow;
    }

    internal static bool CanClaim(Payout payout) => !payout.IsDeleted && payout.TransferId is null &&
        payout.Purpose == PaymentOperationPurpose.Withdrawal && payout.ContextEntityType == nameof(BusinessCustomer) &&
        payout.ContextEntityId.HasValue && payout.FinancialAccountId.HasValue && payout.Amount > 0m &&
        payout.Status == PayoutStatus.Pending && string.IsNullOrWhiteSpace(payout.ProviderPayoutId) && payout.Attempts.Count == 0;

    private static bool SameInstruction(Payout before, Payout after) => before.Id == after.Id &&
        before.ContextEntityType == after.ContextEntityType && before.ContextEntityId == after.ContextEntityId &&
        before.FinancialAccountId == after.FinancialAccountId && before.RelatedEntityType == after.RelatedEntityType &&
        before.RelatedEntityId == after.RelatedEntityId && before.CurrencyCode == after.CurrencyCode &&
        before.Reference == after.Reference && before.Amount == after.Amount &&
        before.PaymentMethod == after.PaymentMethod && before.ProviderCode == after.ProviderCode;

    internal static string MerchantReference(Guid payoutId) => "KXEP-" + payoutId.ToString("N");
    private static PayoutStatus MapStatus(string value) => value.Trim().ToUpperInvariant() switch
    {
        "SUCCESSFUL" or "COMPLETED" => PayoutStatus.Successful,
        "FAILED" or "REJECTED" => PayoutStatus.Failed,
        "REVERSED" => PayoutStatus.Reversed,
        "PROCESSING" => PayoutStatus.Processing,
        _ => PayoutStatus.Initiated
    };

    // No record ToString: the transient request contains beneficiary facts.
    private sealed class DispatchPlan(ComplianceDailyLimitSubjectKey subject, RemittancePayoutRequest? request)
    {
        public ComplianceDailyLimitSubjectKey Subject { get; } = subject;
        public RemittancePayoutRequest? Request { get; } = request;
    }
}
