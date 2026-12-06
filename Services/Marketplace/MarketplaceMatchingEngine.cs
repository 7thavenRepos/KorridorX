using System.Data;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.Marketplace;
using KorridorX.Models.Transfers;
using KorridorX.Services.Treasury;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Marketplace;

public class MarketplaceMatchingEngine : IMarketplaceMatchingEngine
{
    private readonly AppDbContext _db;
    private readonly IMarketplaceSettlementService _settlementService;

    public MarketplaceMatchingEngine(
        AppDbContext db,
        IMarketplaceSettlementService settlementService)
    {
        _db = db;
        _settlementService = settlementService;
    }

    public async Task<int> MatchOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        var matchesCreated = 0;

        while (true)
        {
            Guid matchId;
            await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {

                var incoming = await _db.TradeOrders
                    .Include(x => x.MarketplacePair)
                    .FirstOrDefaultAsync(x => x.Id == orderId && !x.IsDeleted, ct)
                    ?? throw new InvalidOperationException("Trade order not found.");

                if (incoming.MarketplacePair.Status != MarketplacePairStatus.Active ||
                    !IsMatchable(incoming))
                {
                    await tx.RollbackAsync(ct);
                    return matchesCreated;
                }

                var candidate = await FindBestCandidateAsync(incoming, ct);
                if (candidate is null)
                {
                    await tx.RollbackAsync(ct);
                    return matchesCreated;
                }

                if (candidate.OwnerType == incoming.OwnerType && candidate.OwnerId == incoming.OwnerId)
                {
                    // Skip self-match candidate and search again excluding it.
                    candidate = await FindBestCandidateAsync(incoming, ct, candidate.Id);
                    if (candidate is null)
                    {
                        await tx.RollbackAsync(ct);
                        return matchesCreated;
                    }
                }

                // Linked house Send orders cannot bypass the eligibility checks when the
                // book or original Send changes after staging. Do not skip a better
                // ineligible maker: close the immediate remainder instead.
                if (incoming.OwnerType == FinancialAccountOwnerType.Treasury &&
                    incoming.Reference.StartsWith("KXSEND-", StringComparison.Ordinal) &&
                    !await CanMatchLinkedSendAsync(incoming, candidate, ct))
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return matchesCreated;
                }

                var buyOrder = incoming.Side == TradeOrderSide.Buy ? incoming : candidate;
                var sellOrder = incoming.Side == TradeOrderSide.Sell ? incoming : candidate;

                if (!PricesCross(buyOrder, sellOrder))
                {
                    await tx.RollbackAsync(ct);
                    return matchesCreated;
                }

                var executionPrice = candidate.LimitPrice
                    ?? throw new InvalidOperationException("Resting marketplace order has no limit price.");
                var baseQuantity = Math.Min(incoming.RemainingQuantity, candidate.RemainingQuantity);
                var quoteQuantity = baseQuantity * executionPrice;
                var now = DateTime.UtcNow;

                var match = new TradeMatch
                {
                    Reference = GenerateReference("KXMAT"),
                    MarketplacePairId = incoming.MarketplacePairId,
                    MarketplacePair = incoming.MarketplacePair,
                    BuyOrderId = buyOrder.Id,
                    BuyOrder = buyOrder,
                    SellOrderId = sellOrder.Id,
                    SellOrder = sellOrder,
                    MakerOrderId = candidate.Id,
                    TakerOrderId = incoming.Id,
                    Price = executionPrice,
                    BaseQuantity = baseQuantity,
                    QuoteQuantity = quoteQuantity,
                    Status = TradeMatchStatus.Matched,
                    MatchedAt = now
                };

                ApplyFill(incoming, baseQuantity, executionPrice, now);
                ApplyFill(candidate, baseQuantity, executionPrice, now);
                _db.TradeMatches.Add(match);

                try
                {
                    await _db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);

                    matchId = match.Id;
                }
                catch (DbUpdateConcurrencyException)
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    continue;
                }
            }

            // The match is durable. Settlement failures must go to recovery,
            // never back through the match transaction or the fill loop.
            _db.ChangeTracker.Clear();
            await _settlementService.SettleMatchAsync(matchId, ct);
            _db.ChangeTracker.Clear();
            matchesCreated++;
        }
    }

    private async Task<bool> CanMatchLinkedSendAsync(TradeOrder order, TradeOrder candidate, CancellationToken ct)
    {
        var hold = await _db.FinancialReservations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == order.ReservationId, ct);
        if (order.OwnerId != HouseAccountProvisioningRules.TreasuryOwnerId || order.Side != TradeOrderSide.Sell ||
            order.OrderType != TradeOrderType.Limit || order.TimeInForce != TradeOrderTimeInForce.ImmediateOrCancel ||
            hold is null || hold.IsDeleted || hold.Status != FinancialReservationStatus.Active ||
            hold.Type != FinancialReservationType.MarketplaceTrade || hold.RelatedEntityType != nameof(TradeOrder) ||
            hold.RelatedEntityId != order.Id || hold.ContextEntityType != nameof(Transfer) ||
            hold.ContextEntityId is not Guid transferId || transferId == Guid.Empty ||
            order.Id != HouseSendOrderStagingService.OrderIdForTransfer(transferId) ||
            !await HouseSendPayoutHandoff.MatchesReferenceAsync(_db, transferId, order.Reference, ct) || hold.FinancialAccountId != order.BaseFinancialAccountId ||
            hold.Amount != order.OriginalQuantity || hold.RemainingAmount < order.RemainingQuantity)
            return false;
        await HouseSendDispatchFence.LockTransferAsync(_db, transferId, ct);
        var transfer = await _db.Transfers.AsNoTracking().Include(x => x.CustomerProfile)
            .Include(x => x.TransferQuote).Include(x => x.SourceFinancialAccount)
            .SingleOrDefaultAsync(x => x.Id == transferId && !x.IsDeleted, ct);
        if (transfer is null || transfer.SourceAmount != order.OriginalQuantity) return false;
        HouseSendPayoutPin? pin = null;
        if (order.Reference != $"KXSEND-{transferId:N}")
        {
            pin = await HouseSendPayoutHandoff.ReadPendingAsync(_db, transfer, ct);
            if (pin is null || pin.Reference(transferId) != order.Reference ||
                !await _db.FxProviderRateConfigurations.AsNoTracking().AnyAsync(x => !x.IsDeleted && x.IsActive &&
                    x.SourceCurrencyCode == transfer.SourceCurrencyCode && x.DestinationCurrencyCode == transfer.DestinationCurrencyCode &&
                    x.ProviderCode == transfer.ProviderCode && x.ActivatedConnectionKey != null && x.ActivatedConnectionKey != "", ct)) return false;
        }
        if (await SendLiquidityPreviewService.TransferBlockReasonAsync(_db, transfer, ct, pin) is not null)
            return false;
        var pair = await _db.MarketplacePairs.AsNoTracking().Include(x => x.BaseAsset).Include(x => x.QuoteAsset)
            .SingleOrDefaultAsync(x => x.Id == order.MarketplacePairId && !x.IsDeleted, ct);
        if (pair is null || pair.Status != MarketplacePairStatus.Active || pair.BaseAsset.Type != AssetType.Fiat ||
            pair.QuoteAsset.Type != AssetType.Fiat || !pair.BaseAsset.IsSupported || !pair.QuoteAsset.IsSupported ||
            !pair.BaseAsset.TradingEnabled || !pair.QuoteAsset.TradingEnabled ||
            pair.BaseAssetCode != transfer.SourceCurrencyCode || pair.QuoteAssetCode != transfer.DestinationCurrencyCode ||
            pair.BaseAsset.DecimalPlaces is < 0 or > 18 || pair.QuoteAsset.DecimalPlaces is < 0 or > 18 ||
            pair.QuantityIncrement <= 0m || pair.PriceIncrement <= 0m || order.LimitPrice is not decimal limit ||
            limit <= 0m || limit % pair.PriceIncrement != 0m || order.RemainingQuantity % pair.QuantityIncrement != 0m)
            return false;
        var maker = await _db.TradeOrders.AsNoTracking().Include(x => x.Reservation)
            .Include(x => x.BaseFinancialAccount).Include(x => x.QuoteFinancialAccount)
            .SingleOrDefaultAsync(x => x.Id == candidate.Id && !x.IsDeleted, ct);
        try
        {
            if (maker is null || maker.Side != TradeOrderSide.Buy || maker.MarketplacePairId != pair.Id ||
                maker.TimeInForce == TradeOrderTimeInForce.ImmediateOrCancel || !IsMatchable(maker) ||
                maker.LimitPrice != candidate.LimitPrice || maker.RemainingQuantity != candidate.RemainingQuantity ||
                !SendLiquidityPreviewService.IsBackedBid(maker, pair, transfer.CustomerProfile!.UserId)) return false;
            var quantity = Math.Min(order.RemainingQuantity, maker.RemainingQuantity);
            var proceeds = quantity * maker.LimitPrice!.Value;
            return quantity > 0m && decimal.Round(quantity, pair.BaseAsset.DecimalPlaces) == quantity &&
                decimal.Round(proceeds, pair.QuoteAsset.DecimalPlaces) == proceeds && IsMatchable(order);
        }
        catch (OverflowException) { return false; }
    }

    private async Task<TradeOrder?> FindBestCandidateAsync(
        TradeOrder incoming,
        CancellationToken ct,
        Guid? excludedOrderId = null)
    {
        var oppositeSide = incoming.Side == TradeOrderSide.Buy ? TradeOrderSide.Sell : TradeOrderSide.Buy;
        var activeStatuses = new[] { TradeOrderStatus.Open, TradeOrderStatus.PartiallyFilled };
        var now = DateTime.UtcNow;

        var query = _db.TradeOrders
            .Where(x =>
                x.MarketplacePairId == incoming.MarketplacePairId &&
                x.Id != incoming.Id &&
                (!excludedOrderId.HasValue || x.Id != excludedOrderId.Value) &&
                x.Side == oppositeSide &&
                activeStatuses.Contains(x.Status) &&
                x.TimeInForce != TradeOrderTimeInForce.ImmediateOrCancel &&
                x.RemainingQuantity > 0m &&
                (!x.ExpiresAt.HasValue || x.ExpiresAt > now) &&
                x.LimitPrice != null &&
                !x.IsDeleted &&
                !(x.OwnerType == incoming.OwnerType && x.OwnerId == incoming.OwnerId));

        if (incoming.Side == TradeOrderSide.Buy)
        {
            query = query.Where(x => x.LimitPrice <= incoming.LimitPrice);
            return await query
                .OrderBy(x => x.LimitPrice)
                .ThenBy(x => x.CreatedAt)
                .ThenBy(x => x.Id)
                .FirstOrDefaultAsync(ct);
        }

        query = query.Where(x => x.LimitPrice >= incoming.LimitPrice);
        return await query
            .OrderByDescending(x => x.LimitPrice)
            .ThenBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static bool IsMatchable(TradeOrder order) =>
        (order.Status is TradeOrderStatus.Open or TradeOrderStatus.PartiallyFilled) &&
        order.RemainingQuantity > 0m &&
        (!order.ExpiresAt.HasValue || order.ExpiresAt > DateTime.UtcNow) &&
        order.LimitPrice.HasValue;

    private static bool PricesCross(TradeOrder buyOrder, TradeOrder sellOrder) =>
        buyOrder.LimitPrice.HasValue &&
        sellOrder.LimitPrice.HasValue &&
        buyOrder.LimitPrice.Value >= sellOrder.LimitPrice.Value;

    private static void ApplyFill(TradeOrder order, decimal quantity, decimal price, DateTime now)
    {
        var previousFilled = order.FilledQuantity;
        var newFilled = previousFilled + quantity;
        var weightedValue = (order.AverageFillPrice ?? 0m) * previousFilled + price * quantity;

        order.FilledQuantity = newFilled;
        order.RemainingQuantity -= quantity;
        order.AverageFillPrice = newFilled > 0m ? weightedValue / newFilled : null;
        order.LastUpdatedAt = now;

        if (order.RemainingQuantity <= 0m)
        {
            order.RemainingQuantity = 0m;
            order.Status = TradeOrderStatus.Filled;
            order.FilledAt = now;
        }
        else
        {
            order.Status = TradeOrderStatus.PartiallyFilled;
        }
    }

    private static string GenerateReference(string prefix) =>
        $"{prefix}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..Math.Min(60, prefix.Length + 1 + 14 + 1 + 32)];
}
