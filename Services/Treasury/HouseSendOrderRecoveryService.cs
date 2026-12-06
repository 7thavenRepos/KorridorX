using System.Data;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Marketplace;
using KorridorX.Models.Transfers;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

public sealed record HouseSendOrderRecoveryResult(string Outcome, Guid TransferId, Guid OrderId,
    decimal RequestedBase, decimal MatchedBase, decimal SettledBase, decimal SettledQuote,
    decimal RemainingHold)
{
    // An assessment is never permission to start another trade or release a payout.
    public bool ExecutionAllowed => false;
    public bool HasVerifiedNoExposure => Outcome == "ClosedUnfilled";
}

// D1B2A: snapshot-only recovery classification. No provider calls, matching,
// reservation changes, settlement retry or payout dispatch. Not registered in DI.
public static class HouseSendOrderRecoveryService
{
    private const int MaxMatches = 1000;

    public static async Task<HouseSendOrderRecoveryResult> InspectAsync(AppDbContext db,
        Guid transferId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A separate database snapshot is required for house recovery.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        return await InspectInTransactionAsync(db, transferId, ct);
    }

    internal static async Task<HouseSendOrderRecoveryResult> InspectInTransactionAsync(AppDbContext db,
        Guid transferId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A consistent house recovery transaction is required.");
        var orderId = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
        HouseSendOrderRecoveryResult Unknown(string outcome) => new(outcome, transferId, orderId, 0m, 0m, 0m, 0m, 0m);
        var transfer = await db.Transfers.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == transferId, ct);
        if (transfer is null || transfer.IsDeleted) return Unknown("TransferNotFound");
        var order = await db.TradeOrders.IgnoreQueryFilters().AsNoTracking()
            .Include(x => x.Reservation).Include(x => x.MarketplacePair)
            .Include(x => x.BaseFinancialAccount).Include(x => x.QuoteFinancialAccount)
            .SingleOrDefaultAsync(x => x.Id == orderId, ct);
        // No order is not evidence that a caller has permission to execute.
        if (order is null) return Unknown("NoOrder");
        var hold = order.Reservation;
        var pair = order.MarketplacePair;
        if (order.IsDeleted || order.OwnerType != FinancialAccountOwnerType.Treasury ||
            order.OwnerId != HouseAccountProvisioningRules.TreasuryOwnerId || order.Side != TradeOrderSide.Sell ||
            order.OrderType != TradeOrderType.Limit || order.TimeInForce != TradeOrderTimeInForce.ImmediateOrCancel ||
            !await HouseSendPayoutHandoff.MatchesReferenceAsync(db, transferId, order.Reference, ct) || order.LimitPrice is null or <= 0m ||
            pair is null || pair.BaseAssetCode != transfer.SourceCurrencyCode || pair.QuoteAssetCode != transfer.DestinationCurrencyCode ||
            !OwnHouseAccount(order.BaseFinancialAccount, transfer.SourceCurrencyCode) ||
            !OwnHouseAccount(order.QuoteFinancialAccount, transfer.DestinationCurrencyCode) ||
            order.OriginalQuantity <= 0m || order.OriginalQuantity != transfer.SourceAmount ||
            order.FilledQuantity < 0m || order.RemainingQuantity < 0m || order.FilledQuantity + order.RemainingQuantity != order.OriginalQuantity ||
            hold is null || hold.IsDeleted || hold.Type != FinancialReservationType.MarketplaceTrade ||
            hold.RelatedEntityType != nameof(TradeOrder) || hold.RelatedEntityId != orderId ||
            hold.ContextEntityType != nameof(Transfer) || hold.ContextEntityId != transferId ||
            hold.FinancialAccountId != order.BaseFinancialAccountId || hold.Amount != order.OriginalQuantity ||
            hold.CapturedAmount < 0m || hold.ReleasedAmount < 0m || hold.RemainingAmount < 0m)
            return Unknown("RequiresReconciliation");
        var matches = await db.TradeMatches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.SellOrderId == orderId || x.BuyOrderId == orderId)
            .OrderBy(x => x.Id).Take(MaxMatches + 1).ToListAsync(ct);
        if (matches.Count > MaxMatches) return Unknown("RequiresReconciliation");
        var matchIds = matches.Select(x => x.Id).ToArray();
        var trades = await db.Trades.IgnoreQueryFilters().AsNoTracking()
            .Where(x => matchIds.Contains(x.TradeMatchId))
            .Include(x => x.BaseLedgerTransaction).ThenInclude(x => x!.Postings)
            .Include(x => x.QuoteLedgerTransaction).ThenInclude(x => x!.Postings)
            .AsSplitQuery().ToListAsync(ct);
        var byMatch = trades.ToLookup(x => x.TradeMatchId);
        decimal matched = 0m, settled = 0m, proceeds = 0m;
        try
        {
            foreach (var match in matches)
            {
                if (match.IsDeleted || match.SellOrderId != orderId || match.BuyOrderId == orderId ||
                    match.MarketplacePairId != order.MarketplacePairId || match.BaseQuantity <= 0m ||
                    match.QuoteQuantity <= 0m || match.Price < order.LimitPrice.Value)
                    return Unknown("RequiresReconciliation");
                matched += match.BaseQuantity;
                var linked = byMatch[match.Id].ToList();
                if (match.Status is TradeMatchStatus.Matched or TradeMatchStatus.SettlementPending)
                {
                    // A partially persisted trade record is not an ordinary retryable match.
                    if (linked.Count != 0) return Unknown("RequiresReconciliation");
                    continue;
                }
                if (match.Status != TradeMatchStatus.Settled || match.SettledAt is null || linked.Count != 1)
                    return Unknown("RequiresReconciliation");
                var trade = linked[0];
                if (trade.IsDeleted || trade.Status != TradeStatus.Completed || trade.CompletedAt is null ||
                    trade.MarketplacePairId != order.MarketplacePairId || trade.Price != match.Price ||
                    trade.BaseQuantity != match.BaseQuantity || trade.QuoteQuantity != match.QuoteQuantity ||
                    trade.SellerBaseFinancialAccountId != order.BaseFinancialAccountId ||
                    trade.SellerQuoteFinancialAccountId != order.QuoteFinancialAccountId ||
                    trade.BaseLedgerTransactionId == trade.QuoteLedgerTransactionId ||
                    !PostedLeg(trade.BaseLedgerTransaction, trade, match, pair.BaseAssetCode, match.BaseQuantity,
                        trade.SellerBaseFinancialAccountId, trade.BuyerBaseFinancialAccountId) ||
                    !PostedLeg(trade.QuoteLedgerTransaction, trade, match, pair.QuoteAssetCode, match.QuoteQuantity,
                        trade.BuyerQuoteFinancialAccountId, trade.SellerQuoteFinancialAccountId))
                    return Unknown("RequiresReconciliation");
                settled += match.BaseQuantity;
                proceeds += match.QuoteQuantity;
            }
            var open = order.Status is TradeOrderStatus.Open or TradeOrderStatus.PartiallyFilled;
            var closed = order.Status is TradeOrderStatus.Cancelled or TradeOrderStatus.Expired or TradeOrderStatus.Filled;
            var unsettled = matched - settled;
            if ((!open && !closed) || matched != order.FilledQuantity || hold.CapturedAmount != settled ||
                hold.RemainingAmount != unsettled + (open ? order.RemainingQuantity : 0m) ||
                (hold.RemainingAmount > 0m && hold.Status != FinancialReservationStatus.Active) ||
                (hold.RemainingAmount == 0m && hold.Status is not (FinancialReservationStatus.Captured or FinancialReservationStatus.Released)) ||
                (order.Status == TradeOrderStatus.Filled && order.RemainingQuantity != 0m) ||
                (open && order.RemainingQuantity == 0m))
                return Unknown("RequiresReconciliation");
            var outcome = unsettled > 0m ? "AwaitingSettlement" : open ? "AwaitingOrderClosure" :
                matched == 0m ? "ClosedUnfilled" : settled == order.OriginalQuantity ? "FullySettled" : "ClosedPartiallySettled";
            return new(outcome, transferId, orderId, order.OriginalQuantity, matched, settled, proceeds, hold.RemainingAmount);
        }
        catch (OverflowException) { return Unknown("RequiresReconciliation"); }
        // Disposing the snapshot transaction performs no writes.
    }

    private static bool OwnHouseAccount(FinancialAccount? account, string asset) => account is not null &&
        !account.IsDeleted && account.OwnerType == FinancialAccountOwnerType.Treasury &&
        account.OwnerId == HouseAccountProvisioningRules.TreasuryOwnerId && account.AccountType == FinancialAccountType.House &&
        account.AssetCode == asset;

    private static bool PostedLeg(LedgerTransaction? ledger, Trade trade, TradeMatch match,
        string asset, decimal amount, Guid debitAccount, Guid creditAccount) => ledger is not null &&
        !ledger.IsDeleted && ledger.Status == LedgerTransactionStatus.Posted && ledger.Type == LedgerTransactionType.Trade &&
        ledger.ReversalOfTransactionId is null && ledger.ReversedByTransactionId is null && ledger.ReversedAt is null &&
        ledger.AssetCode == asset && ledger.Amount == amount && ledger.RelatedEntityType == nameof(Trade) &&
        ledger.RelatedEntityId == trade.Id && ledger.ContextEntityType == nameof(TradeMatch) && ledger.ContextEntityId == match.Id &&
        debitAccount != creditAccount && ledger.Postings.Count == 2 &&
        ledger.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == debitAccount && x.Side == LedgerPostingSide.Debit &&
            x.BalanceBucket == LedgerBalanceBucket.Held && x.Amount == amount) == 1 &&
        ledger.Postings.Count(x => !x.IsDeleted && x.FinancialAccountId == creditAccount && x.Side == LedgerPostingSide.Credit &&
            x.BalanceBucket == LedgerBalanceBucket.Available && x.Amount == amount) == 1;
}
