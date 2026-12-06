using System.Data;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Transfers;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

public sealed record HouseSendAccountingExposure(Guid TransferId, Guid? PayoutId, string SourceCurrency,
    string DestinationCurrency, decimal SourcePrincipal, decimal TotalPayable, decimal RecipientAmount,
    string TransferState, string? PayoutState, string HouseOrderState, decimal MatchedSource,
    decimal SettledSource, decimal SettledDestination, decimal RemainingHouseHold,
    decimal? CustomerCapturedAmount, bool CustomerCaptureLedgerVerified,
    decimal? GrossDestinationDifferenceBeforeCosts, string AccountingState)
{
    public bool AccountingPosted => false;
    public bool PayoutAuthorized => false;
    public bool RealizedProfitVerified => false;
}

public static class HouseSendAccountingExposureService
{
    public static async Task<HouseSendAccountingExposure?> ReadAsync(AppDbContext db, Guid transferId,
        CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A separate accounting snapshot is required.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        return await ReadInTransactionAsync(db, transferId, ct);
    }

    internal static async Task<HouseSendAccountingExposure?> ReadInTransactionAsync(AppDbContext db, Guid transferId,
        CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A consistent accounting transaction is required.");
        var transfer = await db.Transfers.AsNoTracking().Include(x => x.CustomerProfile)
            .SingleOrDefaultAsync(x => x.Id == transferId && !x.IsDeleted, ct);
        if (transfer is null) return null;
        var recovery = await HouseSendOrderRecoveryService.InspectInTransactionAsync(db, transferId, ct);
        var payouts = await db.Payouts.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TransferId == transferId).Take(2).ToListAsync(ct);
        var payout = payouts.Count == 1 ? payouts[0] : null;
        var holds = await db.FinancialReservations.IgnoreQueryFilters().AsNoTracking().Include(x => x.FinancialAccount)
            .Where(x => x.Type == FinancialReservationType.Transfer && x.RelatedEntityType == nameof(Transfer) &&
                x.RelatedEntityId == transferId).Take(2).ToListAsync(ct);
        var hold = holds.Count == 1 ? holds[0] : null;
        var validHold = hold is not null && !hold.IsDeleted && transfer.CustomerProfile is { IsDeleted: false } customer &&
            transfer.BusinessProfileId is null && transfer.BusinessCustomerId is null &&
            hold.FinancialAccountId == transfer.SourceFinancialAccountId && hold.FinancialAccount is { IsDeleted: false } wallet &&
            wallet.OwnerType == FinancialAccountOwnerType.User && wallet.OwnerId == customer.UserId &&
            wallet.AccountType == FinancialAccountType.Customer && wallet.AssetCode == transfer.SourceCurrencyCode &&
            hold.Amount == transfer.TotalPayableAmount && hold.Amount > 0m && hold.CapturedAmount >= 0m &&
            hold.ReleasedAmount >= 0m && hold.RemainingAmount >= 0m;
        var captureVerified = false;
        if (validHold && hold!.Status == FinancialReservationStatus.Captured && hold.CapturedAt.HasValue &&
            hold.CapturedAmount == hold.Amount && hold.RemainingAmount == 0m && hold.ReleasedAmount == 0m)
        {
            var captures = await db.LedgerTransactions.IgnoreQueryFilters().AsNoTracking().Include(x => x.Postings)
                .Where(x => x.Type == LedgerTransactionType.ReservationCapture && x.RelatedEntityType == nameof(Transfer) &&
                    x.RelatedEntityId == transferId).Take(2).ToListAsync(ct);
            captureVerified = captures.Count == 1 && IsCapture(captures[0], hold, transfer.SourceCurrencyCode);
        }
        var recordedSuccess = payout is { IsDeleted: false, Status: PayoutStatus.Successful, CompletedAt: not null } &&
            payout.Purpose == PaymentOperationPurpose.Remittance && payout.Amount == transfer.DestinationAmount &&
            payout.CurrencyCode == transfer.DestinationCurrencyCode && payout.ProviderCode == transfer.ProviderCode &&
            transfer.Status == TransferStatus.Completed && transfer.CompletedAt.HasValue;
        var state = recovery.Outcome switch
        {
            "NoOrder" => "NoHouseTrade",
            "ClosedUnfilled" => "NoExchangeExposure",
            "AwaitingSettlement" or "AwaitingOrderClosure" => "AwaitingHouseRecovery",
            "FullySettled" or "ClosedPartiallySettled" when !validHold || payouts.Count > 1 ||
                (payout is not null && (payout.IsDeleted || payout.Purpose != PaymentOperationPurpose.Remittance ||
                 payout.Amount != transfer.DestinationAmount || payout.CurrencyCode != transfer.DestinationCurrencyCode ||
                 payout.ProviderCode != transfer.ProviderCode)) => "RequiresReconciliation",
            "FullySettled" or "ClosedPartiallySettled" when recordedSuccess && captureVerified => "TreasuryAccountingRequired",
            "FullySettled" or "ClosedPartiallySettled" when payout?.Status is PayoutStatus.Failed or PayoutStatus.Reversed ||
                transfer.Status is TransferStatus.Failed or TransferStatus.Cancelled or TransferStatus.Refunded or TransferStatus.RefundPending
                => "HouseExposureAfterPayoutFailureOrCancellation",
            "FullySettled" or "ClosedPartiallySettled" when hold!.Status == FinancialReservationStatus.Active &&
                hold.CapturedAmount == 0m && hold.ReleasedAmount == 0m && hold.RemainingAmount == hold.Amount &&
                payout?.Status is null or PayoutStatus.Pending or PayoutStatus.Initiated or PayoutStatus.Processing
                => "HouseExposureAwaitingPayout",
            _ => "RequiresReconciliation"
        };
        // Only a verified full fill can be compared with the whole recipient amount.
        // No actual provider fees or treasury allocation/replenishment have been posted.
        decimal? gross = recovery.Outcome == "FullySettled" && transfer.DestinationAmount > 0m
            ? recovery.SettledQuote - transfer.DestinationAmount : null;
        return new(transferId, payout?.Id, transfer.SourceCurrencyCode, transfer.DestinationCurrencyCode,
            transfer.SourceAmount, transfer.TotalPayableAmount, transfer.DestinationAmount, transfer.Status.ToString(),
            payout?.Status.ToString(), recovery.Outcome, recovery.MatchedBase, recovery.SettledBase,
            recovery.SettledQuote, recovery.RemainingHold, validHold ? hold!.CapturedAmount : null,
            captureVerified, gross, state);
    }

    private static bool IsCapture(LedgerTransaction ledger, FinancialReservation hold, string source) =>
        !ledger.IsDeleted && ledger.Status == LedgerTransactionStatus.Posted && ledger.ReversalOfTransactionId is null &&
        ledger.ReversedByTransactionId is null && ledger.ReversedAt is null && ledger.AssetCode == source &&
        ledger.Amount == hold.CapturedAmount && ledger.Postings.Count == 2 &&
        ledger.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == hold.FinancialAccountId &&
            x.Side == LedgerPostingSide.Debit && x.BalanceBucket == LedgerBalanceBucket.Held && x.Amount == ledger.Amount) == 1 &&
        ledger.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == hold.FinancialAccountId &&
            x.Side == LedgerPostingSide.Credit && x.BalanceBucket == LedgerBalanceBucket.Settlement && x.Amount == ledger.Amount) == 1;
}
