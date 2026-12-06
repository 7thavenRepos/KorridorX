using System.Data;
using System.Diagnostics.CodeAnalysis;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Transfers;
using KorridorX.Models.Marketplace;
using KorridorX.Services.FinancialCore;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

public sealed record HouseSendPrincipalAccountingResult(string Outcome, Guid ReservationId,
    decimal DestinationReserved, decimal DestinationPrincipalCaptured, decimal SourcePrincipalReplenished,
    decimal DestinationResidualHeld)
{
    public bool PayoutAuthorized => false;
    public bool RealizedProfitVerified => false;
}

public sealed record HouseSendAccountingRecoveryResult(string Outcome, decimal SourcePrincipalCompensated = 0m,
    HouseSendPrincipalAccountingResult? Principal = null)
{
    public bool PayoutAuthorized => false;
    public bool RealizedProfitVerified => false;
}

// Accounting primitives. No provider call or payout authorization. The terminal
// payout lifecycle may join its existing transaction; destination return and actual
// fee reconciliation remain separate gates.
// Protect the entire verified full-fill proceeds, not just estimated payout costs.
public static class HouseSendTreasuryAccountingService
{
    private const string Entity = "HouseSendPayoutAccounting";
    private const string Scope = "HouseSendPrincipalReplenishment:v1";
    private const string FillScope = "HouseSendProceedsHold:v1";
    private const string CompensationScope = "HouseSendSourceRefundCompensation:v1";

    // Called only from the marketplace settlement transaction, after the quote
    // credit and before the trade is committed. A committed match is settled even
    // if the payout has since failed; its proceeds remain held for reconciliation.
    internal static async Task StageFillProceedsAsync(AppDbContext db, TradeOrder sellOrder,
        FinancialReservation sourceHold, FinancialAccount destination, TradeMatch match,
        CancellationToken ct)
    {
        if (sellOrder.OwnerType != FinancialAccountOwnerType.Treasury ||
            !sellOrder.Reference.StartsWith("KXSEND-", StringComparison.Ordinal)) return;
        Require(sourceHold.ContextEntityType == nameof(Transfer) && sourceHold.ContextEntityId.HasValue &&
            sourceHold.ContextEntityId != Guid.Empty);
        var transferId = sourceHold.ContextEntityId!.Value;
        Require(db.Database.CurrentTransaction is not null &&
            sellOrder.Id == HouseSendOrderStagingService.OrderIdForTransfer(transferId) &&
            sellOrder.OwnerId == HouseAccountProvisioningRules.TreasuryOwnerId &&
            sourceHold.RelatedEntityType == nameof(TradeOrder) && sourceHold.RelatedEntityId == sellOrder.Id);
        // Preserve the disconnected pre-handoff test primitive. It cannot dispatch.
        if (sellOrder.Reference == $"KXSEND-{transferId:N}") return;
        Require(await HouseSendPayoutHandoff.MatchesReferenceAsync(db, transferId, sellOrder.Reference, ct));
        var payoutId = await db.Payouts.IgnoreQueryFilters().AsNoTracking().Where(x => x.TransferId == transferId)
            .Select(x => x.Id).SingleAsync(ct);
        Require(ValidHouse(destination, destination.AssetCode) && destination.Id == sellOrder.QuoteFinancialAccountId &&
            match.SellOrderId == sellOrder.Id && match.QuoteQuantity > 0m && destination.AvailableBalance >= match.QuoteQuantity);
        var holds = await db.FinancialReservations.IgnoreQueryFilters().Where(x =>
            x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId).Take(2).ToListAsync(ct);
        var ledgers = await db.LedgerTransactions.IgnoreQueryFilters().AsNoTracking().Include(x => x.Postings)
            .Where(x => x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId).ToListAsync(ct);
        var prior = await db.TradeMatches.IgnoreQueryFilters().AsNoTracking().Where(x =>
            x.SellOrderId == sellOrder.Id && x.Id != match.Id && x.Status == TradeMatchStatus.Settled).ToListAsync(ct);
        Require(holds.Count <= 1 && ledgers.Count == prior.Count &&
            ValidFillReserves(ledgers, prior, destination, payoutId, transferId));
        var amount = match.QuoteQuantity;
        var now = DateTime.UtcNow;
        FinancialReservation hold;
        if (holds.Count == 0)
        {
            Require(prior.Count == 0);
            hold = new FinancialReservation
            {
                FinancialAccountId = destination.Id, FinancialAccount = destination,
                Type = FinancialReservationType.Other, RelatedEntityType = Entity, RelatedEntityId = payoutId,
                ContextEntityType = nameof(Transfer), ContextEntityId = transferId,
                Reference = "KXHSR-" + payoutId.ToString("N"), Status = FinancialReservationStatus.Active,
                Amount = amount, ReservedAt = now
            };
            db.FinancialReservations.Add(hold);
        }
        else
        {
            hold = holds[0];
            Require(!hold.IsDeleted && hold.Type == FinancialReservationType.Other &&
                hold.FinancialAccountId == destination.Id && hold.ContextEntityType == nameof(Transfer) &&
                hold.ContextEntityId == transferId && hold.Status == FinancialReservationStatus.Active &&
                hold.CapturedAmount == 0m && hold.ReleasedAmount == 0m && hold.Amount > 0m &&
                hold.Amount == prior.Sum(x => x.QuoteQuantity) && destination.HeldBalance >= hold.Amount);
            hold.Amount += amount;
            hold.LastUpdatedAt = now;
        }
        destination.AvailableBalance -= amount;
        destination.HeldBalance += amount;
        destination.LastUpdatedAt = now;
        var reserve = new LedgerTransaction
        {
            Reference = "KXHSF-" + match.Id.ToString("N"), AssetCode = destination.AssetCode,
            Type = LedgerTransactionType.TransferReservation, Status = LedgerTransactionStatus.Posted,
            Amount = amount, Description = "Hold marketplace proceeds for linked Send payout.",
            RelatedEntityType = Entity, RelatedEntityId = payoutId, ContextEntityType = nameof(Transfer), ContextEntityId = transferId,
            IdempotencyScope = FillScope, IdempotencyKey = match.Id.ToString("N"), PostedAt = now
        };
        reserve.Postings.Add(new LedgerPosting { FinancialAccountId = destination.Id, BalanceBucket = LedgerBalanceBucket.Available,
            Side = LedgerPostingSide.Debit, Amount = amount, AccountBalanceAfter = destination.AvailableBalance });
        reserve.Postings.Add(new LedgerPosting { FinancialAccountId = destination.Id, BalanceBucket = LedgerBalanceBucket.Held,
            Side = LedgerPostingSide.Credit, Amount = amount, AccountBalanceAfter = destination.HeldBalance });
        db.LedgerTransactions.Add(reserve);
    }

    internal static bool ValidFillReserves(IReadOnlyCollection<LedgerTransaction> rows,
        IReadOnlyCollection<TradeMatch> matches, FinancialAccount destination, Guid payoutId, Guid transferId) =>
        rows.Count == matches.Count && matches.All(m => !m.IsDeleted && m.SettledAt.HasValue && m.QuoteQuantity > 0m &&
            rows.Count(r => r.Type == LedgerTransactionType.TransferReservation && r.IdempotencyScope == FillScope &&
                r.IdempotencyKey == m.Id.ToString("N") && ValidLedger(r, destination.AssetCode, m.QuoteQuantity,
                    payoutId, transferId, destination.Id, LedgerBalanceBucket.Available, destination.Id, LedgerBalanceBucket.Held)) == 1);


    public static Task<HouseSendPrincipalAccountingResult> PrepareAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, Guid payoutId, CancellationToken ct = default) =>
        RunAsync(db, reservations, transferId, payoutId, false, ct);

    // The payout claim owns the locks and transaction. No ledger mutation is
    // permitted here; verify the atomic proceeds holds before claiming dispatch.
    internal static Task<HouseSendPrincipalAccountingResult> PrepareInTransactionAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, Guid payoutId, CancellationToken ct) =>
        RunAsync(db, reservations, transferId, payoutId, false, ct, joinTransaction: true);

    public static Task<HouseSendPrincipalAccountingResult> PostPrincipalAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, Guid payoutId, CancellationToken ct = default) =>
        RunAsync(db, reservations, transferId, payoutId, true, ct);

    private static async Task<HouseSendPrincipalAccountingResult> RunAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, Guid payoutId, bool post, CancellationToken ct,
        bool joinTransaction = false)
    {
        EnsureScope(db, transferId, payoutId, joinTransaction);
        await using var tx = joinTransaction ? null : await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await HouseSendDispatchFence.LockTransferAsync(db, transferId, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE", ct);
            var transfer = await db.Transfers.AsNoTracking().Include(x => x.CustomerProfile).Include(x => x.TransferQuote)
                .SingleOrDefaultAsync(x => x.Id == transferId && !x.IsDeleted, ct);
            var payout = await db.Payouts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == payoutId && !x.IsDeleted, ct);
            var exposure = await HouseSendAccountingExposureService.ReadInTransactionAsync(db, transferId, ct);
            Require(transfer is not null && payout is not null && exposure is not null && exposure.PayoutId == payoutId &&
                payout.TransferId == transferId && exposure.HouseOrderState == "FullySettled" &&
                exposure.SettledSource == exposure.SourcePrincipal && exposure.SourcePrincipal > 0m &&
                exposure.TotalPayable >= exposure.SourcePrincipal && exposure.RecipientAmount > 0m &&
                exposure.SettledDestination >= exposure.RecipientAmount && exposure.SourceCurrency != exposure.DestinationCurrency);
            Require(transfer!.TransferType == TransferType.ConsumerToConsumer &&
                transfer.TransferQuote is { IsDeleted: false, IsUsed: true } quote &&
                quote.CustomerProfileId == transfer.CustomerProfileId && quote.ProviderCode == transfer.ProviderCode &&
                quote.SourceCurrencyCode == transfer.SourceCurrencyCode && quote.DestinationCurrencyCode == transfer.DestinationCurrencyCode &&
                quote.SourceAmount == transfer.SourceAmount && quote.DestinationAmount == transfer.DestinationAmount &&
                quote.ProviderRate == transfer.ProviderRate && quote.CustomerRate == transfer.CustomerRate &&
                quote.FeeCurrencyCode == transfer.FeeCurrencyCode && quote.FeeAmount == transfer.FeeAmount &&
                quote.TotalPayableAmount == transfer.TotalPayableAmount && transfer.FeeAmount >= 0m &&
                transfer.FeeCurrencyCode == transfer.SourceCurrencyCode && transfer.TotalPayableAmount == transfer.SourceAmount + transfer.FeeAmount &&
                transfer.SourceFinancialAccountId.HasValue);
            var orderId = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
            var order = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == orderId, ct);
            Require(order.Reference != $"KXSEND-{transferId:N}" &&
                await HouseSendPayoutHandoff.MatchesReferenceAsync(db, transferId, order.Reference, ct));
            if (!post)
            {
                Require(exposure!.AccountingState == "HouseExposureAwaitingPayout" &&
                    transfer!.Status is (TransferStatus.PaymentReceived or TransferStatus.Processing) &&
                    !transfer.IsComplianceHold && !transfer.IsOperationalHold && transfer.RiskDecision == RiskDecision.Allow &&
                    transfer.CustomerProfile?.KycStatus == KycStatus.Approved);
                var pin = await HouseSendPayoutHandoff.ReadPendingAsync(db, transfer, ct, payoutId);
                Require(pin is not null && pin.Reference(transferId) == order.Reference);
            }
            else
            {
                Require(exposure!.AccountingState == "TreasuryAccountingRequired" && exposure.CustomerCaptureLedgerVerified &&
                    exposure.CustomerCapturedAmount == exposure.TotalPayable && payout!.Status == PayoutStatus.Successful &&
                    !string.IsNullOrWhiteSpace(payout.ProviderPayoutId) && !payout.FailedAt.HasValue && !payout.ReversedAt.HasValue &&
                    !await db.Payouts.IgnoreQueryFilters().AnyAsync(x => x.Id != payoutId &&
                        x.ProviderCode == payout.ProviderCode && x.ProviderPayoutId == payout.ProviderPayoutId, ct));
                // No other allocation/refund may have consumed this customer
                // settlement bucket for the same transfer. The dedicated ledger
                // is verified separately below (including on replay).
                Require(!await db.LedgerTransactions.IgnoreQueryFilters().AnyAsync(x =>
                    ((x.RelatedEntityType == nameof(Transfer) && x.RelatedEntityId == transferId) ||
                     (x.ContextEntityType == nameof(Transfer) && x.ContextEntityId == transferId)) &&
                    !(x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId) &&
                    x.Postings.Any(p => p.FinancialAccountId == transfer.SourceFinancialAccountId &&
                        p.BalanceBucket == LedgerBalanceBucket.Settlement && p.Side == LedgerPostingSide.Debit), ct));
            }
            // Lock both house accounts in deterministic order. Serializable isolation
            // rejects a conflicting balance change observed after this snapshot.
            var accounts = await db.FinancialAccounts.FromSqlInterpolated($"SELECT * FROM \"FinancialAccounts\" WHERE \"Id\" IN ({order.BaseFinancialAccountId}, {order.QuoteFinancialAccountId}) ORDER BY \"Id\" FOR UPDATE").ToListAsync(ct);
            var source = accounts.Single(x => x.Id == order.BaseFinancialAccountId);
            var destination = accounts.Single(x => x.Id == order.QuoteFinancialAccountId);
            if (joinTransaction)
            {
                await db.Entry(source).ReloadAsync(ct);
                await db.Entry(destination).ReloadAsync(ct);
            }
            Require(ValidHouse(source, exposure!.SourceCurrency) && ValidHouse(destination, exposure.DestinationCurrency));
            var holds = await db.FinancialReservations.IgnoreQueryFilters().Where(x =>
                x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId).Take(2).ToListAsync(ct);
            var ledgers = await db.LedgerTransactions.IgnoreQueryFilters().AsNoTracking().Include(x => x.Postings)
                .Where(x => (x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId) ||
                    (x.IdempotencyScope == Scope && x.IdempotencyKey == transferId.ToString("N"))).ToListAsync(ct);
            // No late reservation from spendable funds: every settled fill must
            // have been held in the very same transaction as marketplace settlement.
            Require(holds.Count == 1);
            var existing = holds[0];
            Require(!existing.IsDeleted && existing.Type == FinancialReservationType.Other &&
                existing.FinancialAccountId == destination.Id && existing.ContextEntityType == nameof(Transfer) &&
                existing.ContextEntityId == transferId && existing.Amount == exposure.SettledDestination &&
                existing.ReleasedAmount == 0m && existing.RemainingAmount >= 0m &&
                destination.HeldBalance >= existing.RemainingAmount);
            var reserve = ledgers.Where(x => x.Type == LedgerTransactionType.TransferReservation).ToList();
            var fills = await db.TradeMatches.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.SellOrderId == orderId && x.Status == TradeMatchStatus.Settled).ToListAsync(ct);
            Require(fills.Count > 0 && ValidFillReserves(reserve, fills, destination, payoutId, transferId) &&
                fills.Sum(x => x.QuoteQuantity) == existing.Amount);
            if (existing.CapturedAmount == 0m)
            {
                Require(existing.Status == FinancialReservationStatus.Active && ledgers.Count == reserve.Count);
                if (!post)
                {
                    if (!joinTransaction) await tx!.CommitAsync(ct);
                    return Result("ProceedsAlreadyReserved", existing, 0m);
                }
                Require(transfer!.SourceFinancialAccountId.HasValue && transfer.SourceFinancialAccountId != source.Id);
                // Debit the verified customer capture's settlement bucket for
                // principal only; the original source fee stays in that bucket.
                // Capture destination recipient principal from the dedicated hold.
                // Do not release the fee/surplus remainder or recognize profit.
                await reservations.CaptureAsync(existing.Id, exposure.RecipientAmount, null, ct);
                source.AvailableBalance += exposure.SourcePrincipal;
                source.SettledBalance += exposure.SourcePrincipal;
                source.LastUpdatedAt = DateTime.UtcNow;
                var ledger = new LedgerTransaction
                {
                    Reference = "KXHSP-" + transferId.ToString("N"), AssetCode = source.AssetCode,
                    Type = LedgerTransactionType.Treasury, Status = LedgerTransactionStatus.Posted,
                    Amount = exposure.SourcePrincipal, Description = "Replenish house principal from verified completed Send capture.",
                    RelatedEntityType = Entity, RelatedEntityId = payoutId, ContextEntityType = nameof(Transfer), ContextEntityId = transferId,
                    IdempotencyScope = Scope, IdempotencyKey = transferId.ToString("N")
                };
                ledger.Postings.Add(new LedgerPosting { FinancialAccountId = transfer.SourceFinancialAccountId.Value,
                    BalanceBucket = LedgerBalanceBucket.Settlement, Side = LedgerPostingSide.Debit, Amount = ledger.Amount });
                ledger.Postings.Add(new LedgerPosting { FinancialAccountId = source.Id,
                    BalanceBucket = LedgerBalanceBucket.Available, Side = LedgerPostingSide.Credit, Amount = ledger.Amount,
                    AccountBalanceAfter = source.AvailableBalance });
                db.LedgerTransactions.Add(ledger);
                await db.SaveChangesAsync(ct);
                if (!joinTransaction) await tx!.CommitAsync(ct);
                return Result("PrincipalPostedResidualHeld", existing, exposure.SourcePrincipal);
            }
            // Replay never posts a second allocation. Require all original
            // ledger legs to be present, exact, unreversed and linked to this payout.
            Require(post && transfer!.SourceFinancialAccountId.HasValue && existing.CapturedAmount == exposure.RecipientAmount &&
                existing.Status == (existing.RemainingAmount == 0m ? FinancialReservationStatus.Captured : FinancialReservationStatus.Active) &&
                ledgers.Count == reserve.Count + 2);
            var capture = ledgers.Where(x => x.Type == LedgerTransactionType.ReservationCapture).ToList();
            var replenish = ledgers.Where(x => x.Type == LedgerTransactionType.Treasury).ToList();
            Require(capture.Count == 1 && ValidLedger(capture[0], destination.AssetCode, exposure.RecipientAmount, payoutId, transferId,
                destination.Id, LedgerBalanceBucket.Held, destination.Id, LedgerBalanceBucket.External) &&
                replenish.Count == 1 && replenish[0].IdempotencyScope == Scope && replenish[0].IdempotencyKey == transferId.ToString("N") &&
                ValidLedger(replenish[0], source.AssetCode, exposure.SourcePrincipal, payoutId, transferId,
                    transfer.SourceFinancialAccountId.Value, LedgerBalanceBucket.Settlement, source.Id, LedgerBalanceBucket.Available));
            if (!joinTransaction) await tx!.CommitAsync(ct);
            return Result("PrincipalAlreadyPostedResidualHeld", existing, exposure.SourcePrincipal);
        }
        finally { if (!joinTransaction) db.ChangeTracker.Clear(); }
    }

    // Join only a caller-owned transaction after its payout status and customer
    // capture/refund have been saved. The caller owns the savepoint and rollback;
    // do not commit its transaction or detach its tracked payout/transfer.
    internal static async Task<HouseSendAccountingRecoveryResult> RecoverInTransactionAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, Guid payoutId, CancellationToken ct = default)
    {
        EnsureScope(db, transferId, payoutId, true);
        await HouseSendDispatchFence.LockTransferAsync(db, transferId, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE", ct);
        var exposure = await HouseSendAccountingExposureService.ReadInTransactionAsync(db, transferId, ct);
        Require(exposure is not null && exposure.PayoutId == payoutId);
        if (exposure.AccountingState == "TreasuryAccountingRequired" && exposure.HouseOrderState == "FullySettled")
        {
            var principal = await RunAsync(db, reservations, transferId, payoutId, true, ct, joinTransaction: true);
            return new(principal.Outcome, Principal: principal);
        }
        if (exposure.AccountingState == "HouseExposureAfterPayoutFailureOrCancellation")
            return await CompensateRefundedSourceAsync(db, transferId, payoutId, ct, joinTransaction: true);
        return new(exposure.AccountingState);
    }

    private static void EnsureScope(AppDbContext db, Guid transferId, Guid payoutId, bool joinTransaction)
    {
        if (transferId == Guid.Empty || payoutId == Guid.Empty ||
            (joinTransaction ? db.Database.CurrentTransaction is null ||
                db.ChangeTracker.Entries().Any(x => x.State != EntityState.Unchanged) :
                db.Database.CurrentTransaction is not null || db.ChangeTracker.Entries().Any()))
            throw new InvalidOperationException("A saved payout transaction or fresh scope and exact transfer and payout are required.");
    }

    // Recovery never starts a payout or another trade. Failed payouts without a
    // posted principal allocation retain their existing marketplace inventory/hold.
    public static async Task<HouseSendAccountingRecoveryResult> RecoverAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, Guid payoutId, CancellationToken ct = default)
    {
        if (transferId == Guid.Empty || payoutId == Guid.Empty || db.Database.CurrentTransaction is not null ||
            db.ChangeTracker.Entries().Any()) throw new InvalidOperationException("A fresh scope and exact transfer and payout are required.");
        var exposure = await HouseSendAccountingExposureService.ReadAsync(db, transferId, ct);
        Require(exposure is not null && exposure.PayoutId == payoutId);
        if (exposure.AccountingState == "TreasuryAccountingRequired" && exposure.HouseOrderState == "FullySettled")
        {
            var principal = await PostPrincipalAsync(db, reservations, transferId, payoutId, ct);
            return new(principal.Outcome, Principal: principal);
        }
        if (exposure.AccountingState == "HouseExposureAfterPayoutFailureOrCancellation")
            return await CompensateRefundedSourceAsync(db, transferId, payoutId, ct);
        return new(exposure.AccountingState);
    }

    // A provider reversal and a customer wallet refund are different accounting
    // events. The normal refund has already returned the source principal + fee
    // to the customer. If house principal was previously replenished, the same
    // settlement bucket would otherwise have funded both entries. Compensate only
    // that verified source allocation. Never assume the external payout returned
    // destination cash; leave the destination hold/capture unchanged for review.
    private static async Task<HouseSendAccountingRecoveryResult> CompensateRefundedSourceAsync(AppDbContext db,
        Guid transferId, Guid payoutId, CancellationToken ct, bool joinTransaction = false)
    {
        EnsureScope(db, transferId, payoutId, joinTransaction);
        await using var tx = joinTransaction ? null : await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await HouseSendDispatchFence.LockTransferAsync(db, transferId, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE", ct);
            var exposure = await HouseSendAccountingExposureService.ReadInTransactionAsync(db, transferId, ct);
            Require(exposure is not null && exposure.PayoutId == payoutId &&
                exposure.AccountingState == "HouseExposureAfterPayoutFailureOrCancellation");
            var ledgerRows = await db.LedgerTransactions.IgnoreQueryFilters().AsNoTracking().Include(x => x.Postings)
                .Where(x => x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId).ToListAsync(ct);
            var allocations = ledgerRows.Where(x => x.Type == LedgerTransactionType.Treasury &&
                x.IdempotencyScope == Scope).ToList();
            var compensations = ledgerRows.Where(x => x.Type == LedgerTransactionType.Treasury &&
                x.IdempotencyScope == CompensationScope).ToList();
            // No replenishment means there is nothing to claw back. Inventory
            // remains held, and the failed/partial route is an operations case.
            if (allocations.Count == 0 && compensations.Count == 0)
                return new("FailedPayoutExposureHeldForReview");
            Require(allocations.Count == 1 && compensations.Count <= 1 &&
                exposure.HouseOrderState == "FullySettled" && exposure.SettledSource == exposure.SourcePrincipal &&
                exposure.SourcePrincipal > 0m && exposure.TotalPayable >= exposure.SourcePrincipal &&
                exposure.SettledDestination >= exposure.RecipientAmount && exposure.RecipientAmount > 0m);
            var transfer = await db.Transfers.AsNoTracking().Include(x => x.CustomerProfile)
                .SingleAsync(x => x.Id == transferId && !x.IsDeleted, ct);
            var payout = await db.Payouts.AsNoTracking().SingleAsync(x => x.Id == payoutId && !x.IsDeleted, ct);
            // Do not infer an authoritative reversal from a local failure flag.
            // Require the recorded completed payout, later reversal, and actual
            // source refund ledger, with one unique provider payout identity.
            Require(transfer.TransferType == TransferType.ConsumerToConsumer && transfer.BusinessProfileId is null &&
                transfer.BusinessCustomerId is null && transfer.SourceFinancialAccountId.HasValue &&
                transfer.CustomerProfile is { IsDeleted: false } &&
                transfer.Status == TransferStatus.Refunded && payout.TransferId == transferId &&
                payout.Purpose == PaymentOperationPurpose.Remittance && payout.Status == PayoutStatus.Reversed &&
                payout.CompletedAt.HasValue && payout.ReversedAt.HasValue && payout.ReversedAt >= payout.CompletedAt &&
                !string.IsNullOrWhiteSpace(payout.ProviderPayoutId) && payout.ProviderCode == transfer.ProviderCode &&
                payout.Amount == exposure.RecipientAmount && payout.CurrencyCode == exposure.DestinationCurrency &&
                !await db.Payouts.IgnoreQueryFilters().AnyAsync(x => x.Id != payoutId &&
                    x.ProviderCode == payout.ProviderCode && x.ProviderPayoutId == payout.ProviderPayoutId, ct));
            var orderId = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
            var order = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == orderId && !x.IsDeleted, ct);
            Require(order.Reference != $"KXSEND-{transferId:N}" &&
                await HouseSendPayoutHandoff.MatchesReferenceAsync(db, transferId, order.Reference, ct));
            var walletId = transfer.SourceFinancialAccountId!.Value;
            var accounts = await db.FinancialAccounts.FromSqlInterpolated($"SELECT * FROM \"FinancialAccounts\" WHERE \"Id\" IN ({order.BaseFinancialAccountId}, {order.QuoteFinancialAccountId}, {walletId}) ORDER BY \"Id\" FOR UPDATE").ToListAsync(ct);
            var source = accounts.Single(x => x.Id == order.BaseFinancialAccountId);
            var destination = accounts.Single(x => x.Id == order.QuoteFinancialAccountId);
            if (joinTransaction)
            {
                await db.Entry(source).ReloadAsync(ct);
                await db.Entry(destination).ReloadAsync(ct);
            }
            var customer = accounts.Single(x => x.Id == walletId);
            Require(ValidHouse(source, exposure.SourceCurrency) && ValidHouse(destination, exposure.DestinationCurrency) &&
                !customer.IsDeleted && customer.OwnerType == FinancialAccountOwnerType.User &&
                customer.OwnerId == transfer.CustomerProfile!.UserId && customer.AccountType == FinancialAccountType.Customer &&
                customer.AssetCode == exposure.SourceCurrency && walletId != source.Id && walletId != destination.Id);
            var customerHolds = await db.FinancialReservations.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.Type == FinancialReservationType.Transfer && x.RelatedEntityType == nameof(Transfer) &&
                x.RelatedEntityId == transferId).Take(2).ToListAsync(ct);
            Require(customerHolds.Count == 1);
            var refunded = customerHolds[0];
            Require(!refunded.IsDeleted && refunded.FinancialAccountId == walletId && refunded.Amount == exposure.TotalPayable &&
                refunded.Status == FinancialReservationStatus.Released && refunded.CapturedAmount == 0m &&
                refunded.ReleasedAmount == refunded.Amount && refunded.RemainingAmount == 0m && refunded.ReleasedAt.HasValue);
            var customerRows = await db.LedgerTransactions.IgnoreQueryFilters().AsNoTracking().Include(x => x.Postings)
                .Where(x => x.RelatedEntityType == nameof(Transfer) && x.RelatedEntityId == transferId &&
                    (x.Type == LedgerTransactionType.ReservationCapture || x.Type == LedgerTransactionType.ReservationRelease)).ToListAsync(ct);
            Require(customerRows.Count == 2 && customerRows.Count(x => x.Type == LedgerTransactionType.ReservationCapture &&
                ValidCustomerLeg(x, exposure.SourceCurrency, refunded.Amount, transferId, walletId,
                    LedgerBalanceBucket.Held, LedgerBalanceBucket.Settlement)) == 1 &&
                customerRows.Count(x => x.Type == LedgerTransactionType.ReservationRelease &&
                    ValidCustomerLeg(x, exposure.SourceCurrency, refunded.Amount, transferId, walletId,
                        LedgerBalanceBucket.Settlement, LedgerBalanceBucket.Available)) == 1);
            var refundLedgerId = customerRows.Single(r => r.Type == LedgerTransactionType.ReservationRelease).Id;
            Require(!await db.LedgerTransactions.IgnoreQueryFilters().AnyAsync(x =>
                ((x.RelatedEntityType == nameof(Transfer) && x.RelatedEntityId == transferId) ||
                 (x.ContextEntityType == nameof(Transfer) && x.ContextEntityId == transferId)) &&
                !(x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId) &&
                x.Id != refundLedgerId &&
                x.Postings.Any(p => p.FinancialAccountId == walletId && p.BalanceBucket == LedgerBalanceBucket.Settlement &&
                    p.Side == LedgerPostingSide.Debit), ct));
            var holds = await db.FinancialReservations.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId).Take(2).ToListAsync(ct);
            Require(holds.Count == 1);
            var held = holds[0];
            Require(!held.IsDeleted && held.Type == FinancialReservationType.Other && held.FinancialAccountId == destination.Id &&
                held.ContextEntityType == nameof(Transfer) && held.ContextEntityId == transferId &&
                held.Amount == exposure.SettledDestination && held.CapturedAmount == exposure.RecipientAmount &&
                held.ReleasedAmount == 0m && held.RemainingAmount >= 0m && destination.HeldBalance >= held.RemainingAmount &&
                held.Status == (held.RemainingAmount == 0m ? FinancialReservationStatus.Captured : FinancialReservationStatus.Active));
            var fills = await db.TradeMatches.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.SellOrderId == orderId && x.Status == TradeMatchStatus.Settled).ToListAsync(ct);
            var reserves = ledgerRows.Where(x => x.Type == LedgerTransactionType.TransferReservation).ToList();
            var captures = ledgerRows.Where(x => x.Type == LedgerTransactionType.ReservationCapture).ToList();
            Require(fills.Count > 0 && fills.Sum(x => x.QuoteQuantity) == held.Amount &&
                ValidFillReserves(reserves, fills, destination, payoutId, transferId) &&
                captures.Count == 1 && ValidLedger(captures[0], destination.AssetCode, held.CapturedAmount, payoutId, transferId,
                    destination.Id, LedgerBalanceBucket.Held, destination.Id, LedgerBalanceBucket.External) &&
                allocations[0].IdempotencyKey == transferId.ToString("N") &&
                ValidLedger(allocations[0], source.AssetCode, exposure.SourcePrincipal, payoutId, transferId,
                    walletId, LedgerBalanceBucket.Settlement, source.Id, LedgerBalanceBucket.Available) &&
                ledgerRows.Count == reserves.Count + 2 + compensations.Count);
            if (compensations.Count == 1)
            {
                Require(compensations[0].IdempotencyKey == transferId.ToString("N") &&
                    ValidLedger(compensations[0], source.AssetCode, exposure.SourcePrincipal, payoutId, transferId,
                        source.Id, LedgerBalanceBucket.Available, walletId, LedgerBalanceBucket.Settlement));
                if (!joinTransaction) await tx!.CommitAsync(ct);
                return new("SourceAlreadyCompensatedDestinationReview", exposure.SourcePrincipal);
            }
            if (source.AvailableBalance < exposure.SourcePrincipal)
                return new("InsufficientHouseSourceForCompensationReview");
            source.AvailableBalance -= exposure.SourcePrincipal;
            source.SettledBalance -= exposure.SourcePrincipal;
            source.LastUpdatedAt = DateTime.UtcNow;
            var compensation = new LedgerTransaction
            {
                Reference = "KXHSC-" + transferId.ToString("N"), AssetCode = source.AssetCode,
                Type = LedgerTransactionType.Treasury, Status = LedgerTransactionStatus.Posted,
                Amount = exposure.SourcePrincipal, Description = "Compensate house principal allocation after verified consumer wallet refund; destination return requires review.",
                RelatedEntityType = Entity, RelatedEntityId = payoutId, ContextEntityType = nameof(Transfer), ContextEntityId = transferId,
                IdempotencyScope = CompensationScope, IdempotencyKey = transferId.ToString("N")
            };
            compensation.Postings.Add(new LedgerPosting { FinancialAccountId = source.Id,
                BalanceBucket = LedgerBalanceBucket.Available, Side = LedgerPostingSide.Debit, Amount = compensation.Amount,
                AccountBalanceAfter = source.AvailableBalance });
            compensation.Postings.Add(new LedgerPosting { FinancialAccountId = walletId,
                BalanceBucket = LedgerBalanceBucket.Settlement, Side = LedgerPostingSide.Credit, Amount = compensation.Amount });
            db.LedgerTransactions.Add(compensation);
            await db.SaveChangesAsync(ct);
            if (!joinTransaction) await tx!.CommitAsync(ct);
            return new("SourceCompensatedDestinationReview", exposure.SourcePrincipal);
        }
        finally { if (!joinTransaction) db.ChangeTracker.Clear(); }
    }

    private static bool ValidCustomerLeg(LedgerTransaction row, string asset, decimal amount, Guid transferId,
        Guid wallet, LedgerBalanceBucket debit, LedgerBalanceBucket credit) =>
        !row.IsDeleted && row.Status == LedgerTransactionStatus.Posted && row.ReversedAt is null &&
        row.ReversalOfTransactionId is null && row.ReversedByTransactionId is null && row.AssetCode == asset && row.Amount == amount &&
        row.RelatedEntityType == nameof(Transfer) && row.RelatedEntityId == transferId && row.Postings.Count == 2 &&
        row.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == wallet && x.BalanceBucket == debit &&
            x.Side == LedgerPostingSide.Debit && x.Amount == amount) == 1 &&
        row.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == wallet && x.BalanceBucket == credit &&
            x.Side == LedgerPostingSide.Credit && x.Amount == amount) == 1;

    private static HouseSendPrincipalAccountingResult Result(string outcome, FinancialReservation hold, decimal source) =>
        new(outcome, hold.Id, hold.Amount, hold.CapturedAmount, source, hold.RemainingAmount);

    private static void Require([DoesNotReturnIf(false)] bool valid)
    {
        if (!valid) throw new InvalidOperationException("House Send principal accounting requires reconciliation or an eligible pinned payout.");
    }

    private static bool ValidHouse(FinancialAccount a, string asset) => !a.IsDeleted && a.AssetCode == asset &&
        a.OwnerType == FinancialAccountOwnerType.Treasury && a.OwnerId == HouseAccountProvisioningRules.TreasuryOwnerId &&
        a.AccountType == FinancialAccountType.House && a.Status == FinancialAccountStatus.Active &&
        a.AvailableBalance >= 0m && a.HeldBalance >= 0m && a.SettledBalance == a.AvailableBalance + a.HeldBalance;

    internal static bool ValidLedger(LedgerTransaction row, string asset, decimal amount, Guid payoutId, Guid transferId,
        Guid debit, LedgerBalanceBucket debitBucket, Guid credit, LedgerBalanceBucket creditBucket) =>
        !row.IsDeleted && row.Status == LedgerTransactionStatus.Posted && row.ReversedAt is null &&
        row.ReversalOfTransactionId is null && row.ReversedByTransactionId is null && row.AssetCode == asset && row.Amount == amount &&
        row.RelatedEntityType == Entity && row.RelatedEntityId == payoutId && row.ContextEntityType == nameof(Transfer) &&
        row.ContextEntityId == transferId && row.Postings.Count == 2 &&
        row.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == debit && x.BalanceBucket == debitBucket &&
            x.Side == LedgerPostingSide.Debit && x.Amount == amount) == 1 &&
        row.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == credit && x.BalanceBucket == creditBucket &&
            x.Side == LedgerPostingSide.Credit && x.Amount == amount) == 1;
}
