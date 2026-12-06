using System.Data;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Marketplace;
using KorridorX.Models.Transfers;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

// Assessment only: no order, hold, payout, provider call or ledger write.
// Costs are operator estimates in destination currency; the comparison is to
// the saved provider-rate snapshot, not a live or executable provider quote.
public sealed record SendLiquidityBid(decimal Quantity, decimal Price, bool Backed);

public sealed record SendLiquidityAssessment(
    string Outcome, decimal EstimatedGrossProceeds, decimal WorstPriceProceeds,
    decimal SnapshotProviderProceeds, decimal EstimatedAdditionalCost,
    decimal EstimatedNetUplift, decimal WorstCaseNetUplift,
    decimal WorstCaseRecipientSurplus, decimal? IndicativeLimitPrice, int OrdersUsed)
{
    public bool ExecutionAllowed => false;
}

public sealed record SendLiquidityPreview(Guid TransferId, string SourceCurrency,
    string DestinationCurrency, decimal SourceAmount, decimal RecipientAmount,
    decimal SavedProviderRate, decimal SavedCustomerRate, decimal MinimumBenefit,
    DateTime ObservedAt, SendLiquidityAssessment Assessment)
{
    public bool ExecutionAllowed => false;
    public bool ProviderLiquidityVerified => false;
    public string Benchmark => "SavedProviderRateSnapshot";
}

public static class SendLiquidityPreviewService
{
    public const int MaximumOrders = 200;

    public static SendLiquidityAssessment Evaluate(decimal sourceAmount, decimal recipientAmount,
        decimal providerRate, decimal estimatedAdditionalCost, decimal minimumBenefit,
        int destinationDecimals, IReadOnlyList<SendLiquidityBid> orderedBids)
    {
        var baseline = 0m;
        var gross = 0m;
        var worst = 0m;
        var used = 0;
        decimal? limit = null;
        SendLiquidityAssessment Result(string outcome) => new(outcome, gross, worst, baseline,
            estimatedAdditionalCost, gross - estimatedAdditionalCost - baseline,
            worst - estimatedAdditionalCost - baseline, worst - estimatedAdditionalCost - recipientAmount,
            limit, used);
        if (sourceAmount <= 0m || recipientAmount <= 0m || providerRate <= 0m ||
            estimatedAdditionalCost < 0m || minimumBenefit <= 0m || destinationDecimals is < 0 or > 18)
            return new("InvalidEconomics", 0m, 0m, 0m, estimatedAdditionalCost, 0m, 0m, 0m, null, 0);
        try
        {
            baseline = sourceAmount * providerRate;
            // Round the comparison baseline UP to a destination minor unit; never
            // claim a gain from favourable rounding of the provider benchmark.
            var scale = 1m;
            for (var i = 0; i < destinationDecimals; i++) scale *= 10m;
            baseline = decimal.Ceiling(baseline * scale) / scale;
            var remaining = sourceAmount;
            foreach (var bid in orderedBids.Take(MaximumOrders))
            {
                if (!bid.Backed || bid.Quantity <= 0m || bid.Price <= 0m ||
                    (limit.HasValue && bid.Price > limit.Value))
                    return Result("InvalidRestingLiquidity");
                var quantity = Math.Min(remaining, bid.Quantity);
                var proceeds = quantity * bid.Price;
                // Until a common rounding policy is approved, fail closed on a
                // fill which cannot be represented exactly in destination fiat.
                if (decimal.Round(proceeds, destinationDecimals) != proceeds)
                    return Result("UnsupportedPrecision");
                gross += proceeds;
                limit = bid.Price;
                used++;
                remaining -= quantity;
                if (remaining == 0m) break;
            }
            if (remaining != 0m) return Result("InsufficientDepth");
            worst = decimal.Floor(sourceAmount * limit!.Value * scale) / scale;
            // Even the worst admitted limit must cover the recipient and beat
            // the saved baseline by the requested minimum after incremental costs.
            // This is an indicative limit, not permission to execute.
            if (worst - estimatedAdditionalCost - recipientAmount < minimumBenefit ||
                worst - estimatedAdditionalCost - baseline < minimumBenefit)
                return Result("InsufficientBenefit");
            return Result("IndicativeCandidate");
        }
        catch (OverflowException)
        {
            return new("InvalidEconomics", 0m, 0m, 0m, estimatedAdditionalCost, 0m, 0m, 0m, null, 0);
        }
    }

    public static async Task<SendLiquidityPreview?> PreviewAsync(AppDbContext db, Guid transferId,
        decimal estimatedAdditionalCost, decimal minimumBenefit, CancellationToken ct = default)
    {
        if (estimatedAdditionalCost < 0m || minimumBenefit <= 0m)
            throw new ArgumentOutOfRangeException(nameof(minimumBenefit), "Explicit nonnegative cost and positive benefit are required.");
        // All queries use a consistent PostgreSQL snapshot and the database
        // itself rejects writes. No tracked entities or SaveChanges.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        return await AssessInTransactionAsync(db, transferId, estimatedAdditionalCost, minimumBenefit, ct);
    }

    // Shared by the preview and the dormant house-order staging primitive.
    // The caller owns the transaction. Do not expose this as a write endpoint.
    internal static async Task<SendLiquidityPreview?> AssessInTransactionAsync(AppDbContext db, Guid transferId,
        decimal estimatedAdditionalCost, decimal minimumBenefit, CancellationToken ct, HouseSendPayoutPin? pin = null)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A consistent liquidity-assessment transaction is required.");
        if (estimatedAdditionalCost < 0m || minimumBenefit <= 0m)
            throw new ArgumentOutOfRangeException(nameof(minimumBenefit));
        var now = DateTime.UtcNow;
        var transfer = await db.Transfers.AsNoTracking()
            .Include(x => x.CustomerProfile).Include(x => x.TransferQuote)
            .Include(x => x.SourceFinancialAccount)
            .SingleOrDefaultAsync(x => x.Id == transferId && !x.IsDeleted, ct);
        if (transfer is null) return null;
        SendLiquidityPreview Wrap(SendLiquidityAssessment assessment) => new(transfer.Id,
            transfer.SourceCurrencyCode, transfer.DestinationCurrencyCode, transfer.SourceAmount,
            transfer.DestinationAmount, transfer.ProviderRate, transfer.CustomerRate,
            minimumBenefit, now, assessment);
        SendLiquidityPreview Block(string reason) => Wrap(new(reason, 0m, 0m, 0m,
            estimatedAdditionalCost, 0m, 0m, 0m, null, 0));
        var eligibility = await TransferBlockReasonAsync(db, transfer, ct, pin);
        if (eligibility is not null) return Block(eligibility);
        // Initial scope: a configured direct fiat pair (sell the source asset).
        // A reverse-only or crypto pair is deliberately not interpreted here.
        var pair = await db.MarketplacePairs.AsNoTracking().Include(x => x.BaseAsset).Include(x => x.QuoteAsset)
            .SingleOrDefaultAsync(x => x.BaseAssetCode == transfer.SourceCurrencyCode &&
                x.QuoteAssetCode == transfer.DestinationCurrencyCode && !x.IsDeleted &&
                x.Status == MarketplacePairStatus.Active, ct);
        if (pair is null || pair.BaseAsset.Type != AssetType.Fiat || pair.QuoteAsset.Type != AssetType.Fiat ||
            !pair.BaseAsset.IsSupported || !pair.QuoteAsset.IsSupported || !pair.BaseAsset.TradingEnabled || !pair.QuoteAsset.TradingEnabled)
            return Block("NoActiveDirectFiatPair");
        if (pair.QuantityIncrement <= 0m || pair.PriceIncrement <= 0m || transfer.SourceAmount < pair.MinimumOrderQuantity ||
            (pair.MaximumOrderQuantity.HasValue && transfer.SourceAmount > pair.MaximumOrderQuantity.Value) ||
            transfer.SourceAmount % pair.QuantityIncrement != 0m)
            return Block("QuantityOutsidePairRules");
        var orders = await db.TradeOrders.AsNoTracking()
            .Include(x => x.Reservation).Include(x => x.BaseFinancialAccount).Include(x => x.QuoteFinancialAccount)
            .Where(x => x.MarketplacePairId == pair.Id && x.Side == TradeOrderSide.Buy && !x.IsDeleted &&
                (x.Status == TradeOrderStatus.Open || x.Status == TradeOrderStatus.PartiallyFilled) &&
                x.TimeInForce != TradeOrderTimeInForce.ImmediateOrCancel && x.RemainingQuantity > 0m &&
                x.LimitPrice != null && (!x.ExpiresAt.HasValue || x.ExpiresAt > now))
            .OrderByDescending(x => x.LimitPrice).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Take(MaximumOrders).ToListAsync(ct);
        var bids = new List<SendLiquidityBid>();
        try
        {
            foreach (var order in orders)
            {
                var rate = order.LimitPrice!.Value;
                // Do not skip a better but ineligible order: doing so would
                // imply a result inconsistent with price-time priority.
                var backed = IsBackedBid(order, pair, transfer.CustomerProfile!.UserId);
                bids.Add(new(order.RemainingQuantity, rate, backed));
            }
        }
        catch (OverflowException) { return Block("InvalidRestingLiquidity"); }
        return Wrap(Evaluate(transfer.SourceAmount, transfer.DestinationAmount, transfer.ProviderRate,
            estimatedAdditionalCost, minimumBenefit, pair.QuoteAsset.DecimalPlaces, bids));
    }

    internal static async Task<string?> TransferBlockReasonAsync(AppDbContext db, Transfer transfer, CancellationToken ct, HouseSendPayoutPin? pin = null)
    {
        if (transfer.TransferType != TransferType.ConsumerToConsumer || transfer.BusinessProfileId.HasValue ||
            transfer.BusinessCustomerId.HasValue || transfer.CustomerProfile is null ||
            transfer.CustomerProfile.IsDeleted || transfer.CustomerProfile.KycStatus != KycStatus.Approved ||
            transfer.Status != TransferStatus.PaymentReceived || transfer.IsComplianceHold ||
            transfer.IsOperationalHold || transfer.RiskDecision != RiskDecision.Allow)
            return "TransferNotEligibleForPreview";
        var quote = transfer.TransferQuote;
        if (quote is null || quote.IsDeleted || !quote.IsUsed || quote.CustomerProfileId != transfer.CustomerProfileId ||
            quote.SourceCurrencyCode != transfer.SourceCurrencyCode || quote.DestinationCurrencyCode != transfer.DestinationCurrencyCode ||
            quote.SourceAmount != transfer.SourceAmount || quote.DestinationAmount != transfer.DestinationAmount ||
            quote.ProviderRate != transfer.ProviderRate || quote.CustomerRate != transfer.CustomerRate ||
            quote.ProviderCode != transfer.ProviderCode || quote.FeeAmount != transfer.FeeAmount ||
            quote.FeeCurrencyCode != transfer.FeeCurrencyCode || quote.TotalPayableAmount != transfer.TotalPayableAmount ||
            transfer.SourceAmount <= 0m || transfer.DestinationAmount <= 0m || transfer.ProviderRate <= 0m ||
            transfer.CustomerRate <= 0m || transfer.FeeAmount < 0m || transfer.FeeCurrencyCode != transfer.SourceCurrencyCode ||
            transfer.TotalPayableAmount != transfer.SourceAmount + transfer.FeeAmount)
            return "QuoteEconomicsMismatch";
        // A used quote may have passed its original quote-acceptance expiry. We
        // preserve its stored economics and do not reprice a funded transfer.
        if (pin is null)
        {
            if (await db.Payouts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.TransferId == transfer.Id, ct))
                return "PayoutAlreadyExists";
        }
        else if (await HouseSendPayoutHandoff.ReadPendingAsync(db, transfer, ct, pin.PayoutId,
                     pin.WalletId, pin.Environment, pin.ConnectionKey) != pin)
            return "PinnedPayoutHandoffChanged";
        var sourceAccount = transfer.SourceFinancialAccount;
        if (sourceAccount is null || !ValidAccount(sourceAccount, FinancialAccountOwnerType.User,
                transfer.CustomerProfile.UserId, transfer.SourceCurrencyCode))
            return "SourceWalletNotEligible";
        var hold = await db.FinancialReservations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.RelatedEntityType == nameof(Transfer) && x.RelatedEntityId == transfer.Id &&
            x.Type == FinancialReservationType.Transfer && !x.IsDeleted, ct);
        if (hold is null || hold.Status != FinancialReservationStatus.Active || hold.FinancialAccountId != sourceAccount.Id ||
            hold.CapturedAmount != 0m || hold.ReleasedAmount != 0m || hold.RemainingAmount != transfer.TotalPayableAmount ||
            sourceAccount.HeldBalance < hold.RemainingAmount || sourceAccount.SettledBalance < hold.RemainingAmount)
            return "TransferNotFullyReserved";
        return null;
    }

    internal static bool IsBackedBid(TradeOrder order, MarketplacePair pair, Guid senderId)
    {
        if (order.LimitPrice is not decimal rate || pair.PriceIncrement <= 0m || pair.QuantityIncrement <= 0m)
            return false;
        return (order.OwnerType == FinancialAccountOwnerType.User || order.OwnerType == FinancialAccountOwnerType.Business) &&
                    !(order.OwnerType == FinancialAccountOwnerType.User && order.OwnerId == senderId) &&
                    order.OrderType == TradeOrderType.Limit && rate > 0m && rate % pair.PriceIncrement == 0m &&
                    order.RemainingQuantity % pair.QuantityIncrement == 0m &&
                    ValidAccount(order.BaseFinancialAccount, order.OwnerType, order.OwnerId, pair.BaseAssetCode) &&
                    ValidAccount(order.QuoteFinancialAccount, order.OwnerType, order.OwnerId, pair.QuoteAssetCode) &&
                    order.Reservation is { IsDeleted: false, Status: FinancialReservationStatus.Active, Type: FinancialReservationType.MarketplaceTrade } reservation &&
                    reservation.RelatedEntityType == nameof(TradeOrder) && reservation.RelatedEntityId == order.Id &&
                    reservation.FinancialAccountId == order.QuoteFinancialAccountId &&
                    reservation.RemainingAmount >= order.RemainingQuantity * rate &&
                    order.QuoteFinancialAccount.HeldBalance >= reservation.RemainingAmount &&
                    order.QuoteFinancialAccount.SettledBalance >= reservation.RemainingAmount;
    }

    private static bool ValidAccount(FinancialAccount account, FinancialAccountOwnerType ownerType, Guid ownerId, string assetCode) =>
        account is not null && !account.IsDeleted && account.Status == FinancialAccountStatus.Active &&
        account.AccountType == FinancialAccountType.Customer && account.OwnerType == ownerType && account.OwnerId == ownerId &&
        account.AssetCode == assetCode && account.HeldBalance >= 0m && account.AvailableBalance >= 0m && account.SettledBalance >= 0m;
}
