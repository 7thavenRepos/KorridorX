using System.Data;
using System.Security.Cryptography;
using System.Text;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Marketplace;
using KorridorX.Models.Transfers;
using KorridorX.Services.FinancialCore;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

public sealed record HouseSendOrderStageResult(string Outcome, Guid? OrderId, bool Created);

// D1B1: deliberately not registered in DI, not exposed over HTTP and not
// called by Send or a background worker. The stored provider rate is only an
// indicative benchmark. Live use requires the later provider-liquidity,
// current-price, execution/fallback and recovery gates. This method reserves
// existing company funds; it does not touch the customer hold or a payout.
public static class HouseSendOrderStagingService
{
    public static Guid OrderIdForTransfer(Guid transferId)
    {
        if (transferId == Guid.Empty) throw new ArgumentException("A transfer ID is required.", nameof(transferId));
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"KorridorX:HouseSendOrder:v1:{transferId:N}")).AsSpan(0, 16));
    }

    // Legacy isolated-test primitive. The routing coordinator uses StageAssessedAsync instead.
    public static Task<HouseSendOrderStageResult> StageAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId,
        decimal estimatedAdditionalCost, decimal minimumBenefit, CancellationToken ct = default) =>
        StageCoreAsync(db, reservations, transferId, estimatedAdditionalCost, minimumBenefit, null, ct);

    internal static Task<HouseSendOrderStageResult> StageAssessedAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId, HouseSendExecutionAssessment assessment,
        CancellationToken ct)
    {
        var evidence = assessment.Evidence;
        if (assessment.Outcome != "CurrentChecksPassed" || !assessment.ProviderWalletChecked ||
            evidence is null || evidence.Preview.TransferId != transferId || evidence.ValidUntilUtc <= DateTime.UtcNow)
            return Task.FromResult(new HouseSendOrderStageResult("AssessmentNotVerified", null, false));
        return StageCoreAsync(db, reservations, transferId, evidence.Preview.Assessment.EstimatedAdditionalCost,
            evidence.Preview.MinimumBenefit, evidence, ct);
    }

    private static async Task<HouseSendOrderStageResult> StageCoreAsync(AppDbContext db,
        IFinancialReservationService reservations, Guid transferId,
        decimal estimatedAdditionalCost, decimal minimumBenefit, HouseSendAssessmentEvidence? evidence,
        CancellationToken ct)
    {
        var orderId = OrderIdForTransfer(transferId);
        if (estimatedAdditionalCost < 0m || minimumBenefit <= 0m)
            throw new ArgumentOutOfRangeException(nameof(minimumBenefit));
        // Require a fresh scope so neither a tracked stale balance nor an unrelated
        // pending write can enter the serializable financial transaction.
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.Entries().Any())
            throw new InvalidOperationException("A fresh database scope is required for house order staging.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await HouseSendDispatchFence.LockTransferAsync(db, transferId, ct);
            var owner = HouseAccountProvisioningRules.TreasuryOwnerId;
            // Include deleted rows: terminal/expired/deleted intents must never be recreated.
            var existing = await db.TradeOrders.IgnoreQueryFilters().AsNoTracking().Include(x => x.Reservation)
                .SingleOrDefaultAsync(x => x.Id == orderId, ct);
            if (existing is not null)
            {
                var hold = existing.Reservation;
                if (existing.IsDeleted || existing.OwnerType != FinancialAccountOwnerType.Treasury ||
                    existing.OwnerId != owner || existing.Side != TradeOrderSide.Sell ||
                    existing.OrderType != TradeOrderType.Limit || existing.TimeInForce != TradeOrderTimeInForce.ImmediateOrCancel ||
                    hold is null || hold.IsDeleted || hold.Type != FinancialReservationType.MarketplaceTrade ||
                    hold.RelatedEntityType != nameof(TradeOrder) || hold.RelatedEntityId != orderId ||
                    hold.ContextEntityType != nameof(Transfer) || hold.ContextEntityId != transferId ||
                    hold.FinancialAccountId != existing.BaseFinancialAccountId || hold.Amount != existing.OriginalQuantity)
                    throw new InvalidOperationException("Existing house order requires reconciliation.");
                return new("AlreadyStaged", orderId, false);
            }
            var preview = await SendLiquidityPreviewService.AssessInTransactionAsync(db, transferId,
                estimatedAdditionalCost, minimumBenefit, ct, evidence?.Pin);
            if (preview is null) return new("TransferNotFound", null, false);
            if (preview.Assessment.Outcome != "IndicativeCandidate" || !preview.Assessment.IndicativeLimitPrice.HasValue)
                return new(preview.Assessment.Outcome, null, false);

            var pair = await db.MarketplacePairs.AsNoTracking().Include(x => x.BaseAsset).Include(x => x.QuoteAsset)
                .SingleAsync(x => !x.IsDeleted && x.Status == MarketplacePairStatus.Active &&
                    x.BaseAssetCode == preview.SourceCurrency && x.QuoteAssetCode == preview.DestinationCurrency, ct);
            if (evidence is not null)
            {
                var previous = evidence.Preview;
                var config = await db.FxProviderRateConfigurations.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == evidence.ConfigId && !x.IsDeleted && x.IsActive, ct);
                var providerCode = await db.Transfers.AsNoTracking().Where(x => x.Id == transferId && !x.IsDeleted)
                    .Select(x => x.ProviderCode).SingleAsync(ct);
                if (evidence.ValidUntilUtc <= DateTime.UtcNow || config is null || config.Revision != evidence.Revision ||
                    config.ActivatedConnectionKey != evidence.ConnectionKey || config.ProviderRateId != evidence.RateId ||
                    !string.Equals(config.ProviderCode, evidence.ProviderCode, StringComparison.OrdinalIgnoreCase) ||
                    providerCode != evidence.ProviderCode || config.SourceCurrencyCode != preview.SourceCurrency ||
                    config.DestinationCurrencyCode != preview.DestinationCurrency ||
                    preview.SourceCurrency != previous.SourceCurrency || preview.DestinationCurrency != previous.DestinationCurrency ||
                    preview.SourceAmount != previous.SourceAmount || preview.RecipientAmount != previous.RecipientAmount ||
                    preview.SavedProviderRate != previous.SavedProviderRate || preview.SavedCustomerRate != previous.SavedCustomerRate ||
                    pair.QuoteAsset.DecimalPlaces != evidence.DestinationDecimals ||
                    preview.Assessment.IndicativeLimitPrice < previous.Assessment.IndicativeLimitPrice ||
                    !HouseSendExecutionAssessmentService.TryAssessBenefit(preview, evidence.ProviderRate,
                        evidence.DestinationDecimals, out _))
                    return new("AssessmentChangedOrExpired", null, false);
            }
            var accounts = await db.FinancialAccounts.AsNoTracking().Where(x => !x.IsDeleted &&
                x.OwnerType == FinancialAccountOwnerType.Treasury && x.OwnerId == owner &&
                x.AccountType == FinancialAccountType.House &&
                (x.AssetCode == preview.SourceCurrency || x.AssetCode == preview.DestinationCurrency)).ToListAsync(ct);
            var source = accounts.SingleOrDefault(x => x.AssetCode == preview.SourceCurrency);
            var destination = accounts.SingleOrDefault(x => x.AssetCode == preview.DestinationCurrency);
            if (!ValidHouseAccount(source) || !ValidHouseAccount(destination))
                return new("HouseAccountsNotEligible", null, false);
            if (source!.AvailableBalance < preview.SourceAmount)
                return new("InsufficientHouseFunds", null, false);
            if (decimal.Round(preview.SourceAmount, pair.BaseAsset.DecimalPlaces) != preview.SourceAmount)
                return new("UnsupportedPrecision", null, false);
            var now = DateTime.UtcNow;
            if (evidence is not null && evidence.ValidUntilUtc <= now)
                return new("AssessmentChangedOrExpired", null, false);
            var order = new TradeOrder
            {
                Id = orderId, Reference = evidence?.Pin?.Reference(transferId) ?? $"KXSEND-{transferId:N}", MarketplacePairId = pair.Id,
                OwnerType = FinancialAccountOwnerType.Treasury, OwnerId = owner,
                BaseFinancialAccountId = source.Id, QuoteFinancialAccountId = destination!.Id,
                Side = TradeOrderSide.Sell, OrderType = TradeOrderType.Limit,
                TimeInForce = TradeOrderTimeInForce.ImmediateOrCancel, Status = TradeOrderStatus.PendingReservation,
                OriginalQuantity = preview.SourceAmount, RemainingQuantity = preview.SourceAmount,
                LimitPrice = preview.Assessment.IndicativeLimitPrice.Value, CreatedAt = now
            };
            db.TradeOrders.Add(order);
            await db.SaveChangesAsync(ct);
            var reservation = await reservations.ReserveAsync(source.Id, FinancialReservationType.MarketplaceTrade,
                nameof(TradeOrder), order.Id, preview.SourceAmount, null, nameof(Transfer), transferId, ct);
            order.ReservationId = reservation.Id;
            order.Reservation = reservation;
            order.Status = TradeOrderStatus.Open;
            order.OpenedAt = DateTime.UtcNow;
            order.ExpiresAt = order.OpenedAt.Value.AddMinutes(1);
            if (evidence is not null && evidence.ValidUntilUtc < order.ExpiresAt.Value)
                order.ExpiresAt = evidence.ValidUntilUtc;
            order.LastUpdatedAt = order.OpenedAt;
            await db.SaveChangesAsync(ct);
            if (order.ExpiresAt <= DateTime.UtcNow)
                return new("AssessmentChangedOrExpired", null, false); // transaction rolls back
            await tx.CommitAsync(ct);
            return new("Staged", orderId, true);
        }
        finally
        {
            // A serializable/unique-key failure propagates; the future caller must
            // recover by reading the same deterministic ID, not mint a new order.
            db.ChangeTracker.Clear();
        }
    }

    private static bool ValidHouseAccount(FinancialAccount? account) => account is not null &&
        account.Status == FinancialAccountStatus.Active && !account.IsDeleted &&
        account.OwnerType == FinancialAccountOwnerType.Treasury &&
        account.OwnerId == HouseAccountProvisioningRules.TreasuryOwnerId &&
        account.AccountType == FinancialAccountType.House &&
        account.SettledBalance >= 0m && account.AvailableBalance >= 0m && account.HeldBalance >= 0m &&
        account.SettledBalance == account.AvailableBalance + account.HeldBalance;
}
