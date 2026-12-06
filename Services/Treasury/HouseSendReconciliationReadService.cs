using System.Data;
using KorridorX.Data;
using KorridorX.Infrastructure;
using KorridorX.Models.Enums;
using KorridorX.Models.Transfers;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

public sealed record HouseSendInventoryItem(Guid OrderId, string? OrderReference, Guid? TransferId,
    string? TransferReference, DateTime CreatedAt, string OrderStatus, bool RequiresLinkReview);

public sealed record HouseSendReconciliationReport(Guid TransferId, string TransferReference,
    Guid OrderId, bool OperationalHold, bool ComplianceHold, HouseSendAccountingExposure Exposure,
    string ReviewState, Guid? ProceedsReservationId = null, decimal? RecordedProceedsReserved = null,
    decimal? RecordedDestinationCaptured = null, decimal? RecordedResidualHeld = null,
    bool ProceedsReserveLedgerVerified = false, bool SourceReplenishmentLedgerVerified = false,
    bool DestinationCaptureLedgerVerified = false, bool SourceCompensationLedgerVerified = false)
{
    // Ledger observations do not establish provider cash, actual costs or realized profit.
    public bool RealizedProfitVerified => false;
    public bool PayoutAuthorized => false;
}

public static class HouseSendReconciliationReadService
{
    private const string Entity = "HouseSendPayoutAccounting";
    private const string ReplenishScope = "HouseSendPrincipalReplenishment:v1";
    private const string CompensateScope = "HouseSendSourceRefundCompensation:v1";
    private const int MaxFills = 1000;

    public static async Task<(IReadOnlyList<HouseSendInventoryItem> Items, PageMeta Meta)> ListAsync(
        AppDbContext db, int page, int pageSize, CancellationToken ct = default)
    {
        if (page is < 1 or > 100000 || pageSize is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(page), "Page must be 1–100000 and page size 1–50.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        // Include suspect links and soft-deleted orders for operations review instead
        // of silently excluding them. No customer identity or provider credentials.
        var query = db.TradeOrders.IgnoreQueryFilters().AsNoTracking().Where(x =>
            x.Reference.StartsWith("KXSEND-") ||
            (x.OwnerType == FinancialAccountOwnerType.Treasury &&
             x.OwnerId == HouseAccountProvisioningRules.TreasuryOwnerId && x.Reservation != null &&
             x.Reservation.ContextEntityType == nameof(Transfer)));
        var count = await query.CountAsync(ct);
        var orders = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new { x.Id, x.Reference, x.CreatedAt, x.Status, x.IsDeleted, x.OwnerType, x.OwnerId,
                ContextId = x.Reservation == null ? (Guid?)null : x.Reservation.ContextEntityId,
                ContextType = x.Reservation == null ? null : x.Reservation.ContextEntityType }).ToListAsync(ct);
        var links = orders.Select(x => ParseTransferLink(x.Id, x.Reference)).ToArray();
        var ids = links.OfType<Guid>().Distinct().ToArray();
        var transfers = await db.Transfers.AsNoTracking().Where(x => ids.Contains(x.Id) && !x.IsDeleted)
            .Select(x => new { x.Id, x.Reference }).ToDictionaryAsync(x => x.Id, x => x.Reference, ct);
        var items = new List<HouseSendInventoryItem>(orders.Count);
        for (var i = 0; i < orders.Count; i++)
        {
            var order = orders[i];
            var link = links[i];
            string? reference = null;
            var found = link.HasValue && transfers.TryGetValue(link.Value, out reference);
            var review = !found || order.IsDeleted || order.OwnerType != FinancialAccountOwnerType.Treasury ||
                order.OwnerId != HouseAccountProvisioningRules.TreasuryOwnerId ||
                order.ContextType != nameof(Transfer) || order.ContextId != link;
            items.Add(new(order.Id, link.HasValue ? order.Reference : null, link, reference,
                order.CreatedAt, order.Status.ToString(), review));
        }
        return (items, new PageMeta { Page = page, PageSize = pageSize, TotalItems = count });
    }

    public static Guid? ParseTransferLink(Guid orderId, string reference)
    {
        if (!reference.StartsWith("KXSEND-", StringComparison.Ordinal) || reference.Length is not (39 or 56) ||
            (reference.Length == 56 && (reference[39] != '-' || !reference[40..].All(Uri.IsHexDigit))) ||
            !Guid.TryParseExact(reference.Substring(7, 32), "N", out var transferId) || transferId == Guid.Empty ||
            HouseSendOrderStagingService.OrderIdForTransfer(transferId) != orderId)
            return null;
        return transferId;
    }

    public static async Task<HouseSendReconciliationReport?> ReadAsync(AppDbContext db, Guid transferId,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var exposure = await HouseSendAccountingExposureService.ReadInTransactionAsync(db, transferId, ct);
        if (exposure is null) return null;
        var transfer = await db.Transfers.AsNoTracking().SingleAsync(x => x.Id == transferId, ct);
        var orderId = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
        var result = new HouseSendReconciliationReport(transferId, transfer.Reference, orderId,
            transfer.IsOperationalHold, transfer.IsComplianceHold, exposure, exposure.AccountingState);
        if (exposure.HouseOrderState is "NoOrder" or "ClosedUnfilled") return result;
        if (exposure.HouseOrderState == "RequiresReconciliation") return result with { ReviewState = "RequiresReconciliation" };
        var payoutId = exposure.PayoutId;
        if (!payoutId.HasValue) return result with { ReviewState = "NoUniquePayoutForAccounting" };
        var order = await db.TradeOrders.AsNoTracking().Include(x => x.QuoteFinancialAccount)
            .SingleOrDefaultAsync(x => x.Id == orderId, ct);
        if (order is null || transfer.SourceFinancialAccountId is not Guid wallet ||
            order.QuoteFinancialAccount is not { } destination)
            return result with { ReviewState = "RequiresReconciliation" };
        var holds = await db.FinancialReservations.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId.Value).Take(2).ToListAsync(ct);
        var ledgers = await db.LedgerTransactions.IgnoreQueryFilters().AsNoTracking().Include(x => x.Postings)
            .Where(x => x.RelatedEntityType == Entity && x.RelatedEntityId == payoutId.Value)
            .OrderBy(x => x.Id).Take(MaxFills + 4).ToListAsync(ct);
        if (holds.Count == 0 && ledgers.Count == 0 && exposure.SettledDestination == 0m) return result;
        if (holds.Count != 1 || ledgers.Count > MaxFills + 3)
            return result with { ReviewState = "RequiresReconciliation" };
        var hold = holds[0];
        if (hold.IsDeleted || hold.Type != FinancialReservationType.Other || hold.FinancialAccountId != destination.Id ||
            hold.ContextEntityType != nameof(Transfer) || hold.ContextEntityId != transferId ||
            hold.Amount <= 0m || hold.Amount != exposure.SettledDestination || hold.CapturedAmount < 0m ||
            hold.ReleasedAmount != 0m || hold.RemainingAmount < 0m || destination.HeldBalance < hold.RemainingAmount ||
            hold.Status != (hold.RemainingAmount == 0m ? FinancialReservationStatus.Captured : FinancialReservationStatus.Active))
            return result with { ReviewState = "RequiresReconciliation" };
        result = result with { ProceedsReservationId = hold.Id, RecordedProceedsReserved = hold.Amount,
            RecordedDestinationCaptured = hold.CapturedAmount, RecordedResidualHeld = hold.RemainingAmount };
        var fills = await db.TradeMatches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.SellOrderId == orderId && x.Status == TradeMatchStatus.Settled).Take(MaxFills + 1).ToListAsync(ct);
        var reserves = ledgers.Where(x => x.Type == LedgerTransactionType.TransferReservation).ToList();
        var reserveValid = fills.Count is > 0 and <= MaxFills && fills.Sum(x => x.QuoteQuantity) == hold.Amount &&
            HouseSendTreasuryAccountingService.ValidFillReserves(reserves, fills, destination, payoutId.Value, transferId);
        var allocations = ledgers.Where(x => x.Type == LedgerTransactionType.Treasury && x.IdempotencyScope == ReplenishScope).ToList();
        var captures = ledgers.Where(x => x.Type == LedgerTransactionType.ReservationCapture).ToList();
        var compensations = ledgers.Where(x => x.Type == LedgerTransactionType.Treasury && x.IdempotencyScope == CompensateScope).ToList();
        var source = order.BaseFinancialAccountId;
        bool SourceLegValid(KorridorX.Models.FinancialCore.LedgerTransaction row, bool compensate) =>
            row.IdempotencyKey == transferId.ToString("N") && exposure.SourcePrincipal > 0m &&
            HouseSendTreasuryAccountingService.ValidLedger(row, exposure.SourceCurrency, exposure.SourcePrincipal,
                payoutId.Value, transferId, compensate ? source : wallet,
                compensate ? LedgerBalanceBucket.Available : LedgerBalanceBucket.Settlement,
                compensate ? wallet : source, compensate ? LedgerBalanceBucket.Settlement : LedgerBalanceBucket.Available);
        var allocationValid = allocations.Count == 1 && SourceLegValid(allocations[0], false);
        var captureValid = captures.Count == 1 && hold.CapturedAmount == exposure.RecipientAmount && exposure.RecipientAmount > 0m &&
            HouseSendTreasuryAccountingService.ValidLedger(captures[0], exposure.DestinationCurrency, exposure.RecipientAmount,
                payoutId.Value, transferId, destination.Id, LedgerBalanceBucket.Held, destination.Id, LedgerBalanceBucket.External);
        var compensationValid = compensations.Count == 1 && SourceLegValid(compensations[0], true);
        var state = "RequiresReconciliation";
        if (reserveValid && ledgers.Count == reserves.Count + allocations.Count + captures.Count + compensations.Count)
        {
            if (allocations.Count == 0 && captures.Count == 0 && compensations.Count == 0 && hold.CapturedAmount == 0m)
                state = exposure.AccountingState;
            else if (allocationValid && captureValid && exposure.HouseOrderState == "FullySettled")
            {
                if (compensationValid && exposure.PayoutState == "Reversed" && exposure.TransferState == "Refunded")
                    state = "SourceCompensationLedgerPostedDestinationReview";
                else if (compensations.Count == 0 && exposure.PayoutState == "Successful" && exposure.TransferState == "Completed" &&
                    exposure.CustomerCaptureLedgerVerified)
                    state = "PrincipalLedgerPostedProviderCostsReview";
            }
        }
        return result with { ReviewState = state, ProceedsReserveLedgerVerified = reserveValid,
            SourceReplenishmentLedgerVerified = allocationValid, DestinationCaptureLedgerVerified = captureValid,
            SourceCompensationLedgerVerified = compensationValid };
    }
}
