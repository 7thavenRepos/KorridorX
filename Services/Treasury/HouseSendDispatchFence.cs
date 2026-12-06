using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Services.FinancialCore;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

// The ordinary no-exposure path remains unchanged. A separate routed branch
// requires exact full settlement and verified accounting under the same claim lock.
public static class HouseSendDispatchFence
{
    public static async Task LockTransferAsync(AppDbContext db, Guid transferId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null || transferId == Guid.Empty)
            throw new InvalidOperationException("A valid transfer and financial transaction are required.");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Transfers\" WHERE \"Id\" = {transferId} FOR UPDATE", ct);
    }

    // Must be invoked inside the existing dispatch claim AFTER locking the
    // transfer and payout rows, BEFORE creating an attempt or changing status.
    public static async Task EnsureNormalDispatchAllowedAsync(AppDbContext db, Guid transferId,
        Guid payoutId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A payout claim transaction is required.");
        var id = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
        var order = await db.TradeOrders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == id).Select(x => new { x.Reference, x.Status, x.IsDeleted }).SingleOrDefaultAsync(ct);
        if (order is null) return;
        if (!order.IsDeleted && order.Status is (TradeOrderStatus.Cancelled or TradeOrderStatus.Expired) &&
            order.Reference != $"KXSEND-{transferId:N}" &&
            await db.Payouts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == payoutId &&
                x.TransferId == transferId && !x.IsDeleted, ct) &&
            await HouseSendPayoutHandoff.MatchesReferenceAsync(db, transferId, order.Reference, ct))
        {
            var state = await HouseSendOrderRecoveryService.InspectInTransactionAsync(db, transferId, ct);
            if (state.HasVerifiedNoExposure) return;
        }
        throw new InvalidOperationException("Linked house trade requires reconciliation before payout dispatch.");
    }

    // Only called after a fresh provider wallet/liquidity observation, within
    // the existing payout claim holding the transfer and payout row locks.
    // A verified hold is not itself a payout; all existing claim checks remain.
    public static async Task EnsureRoutedDispatchAllowedAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, Guid payoutId,
        string walletId, string environment, string connectionKey, decimal feeAllowance, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null || feeAllowance < 0m ||
            string.IsNullOrWhiteSpace(walletId) || string.IsNullOrWhiteSpace(environment) ||
            string.IsNullOrWhiteSpace(connectionKey))
            throw new InvalidOperationException("Linked house trade requires reconciliation before payout dispatch.");
        var transfer = await db.Transfers.AsNoTracking().Include(x => x.CustomerProfile)
            .Include(x => x.TransferQuote).Include(x => x.SourceFinancialAccount)
            .SingleOrDefaultAsync(x => x.Id == transferId && !x.IsDeleted, ct);
        var pin = transfer is null ? null : await HouseSendPayoutHandoff.ReadPendingAsync(db, transfer, ct,
            payoutId, walletId, environment, connectionKey);
        if (pin is null || transfer is null ||
            await SendLiquidityPreviewService.TransferBlockReasonAsync(db, transfer, ct, pin) is not null)
            throw new InvalidOperationException("Linked house trade requires reconciliation before payout dispatch.");
        var state = await HouseSendOrderRecoveryService.InspectInTransactionAsync(db, transferId, ct);
        if (state.Outcome != "FullySettled" || state.SettledBase != transfer.SourceAmount ||
            state.SettledQuote < transfer.DestinationAmount + feeAllowance)
            throw new InvalidOperationException("Linked house trade requires reconciliation before payout dispatch.");
        var prepared = await HouseSendTreasuryAccountingService.PrepareInTransactionAsync(db, reservations,
            transferId, payoutId, ct);
        if (prepared.Outcome != "ProceedsAlreadyReserved" || prepared.DestinationReserved != state.SettledQuote ||
            prepared.DestinationResidualHeld != state.SettledQuote)
            throw new InvalidOperationException("Linked house trade requires reconciliation before payout dispatch.");
    }
}

