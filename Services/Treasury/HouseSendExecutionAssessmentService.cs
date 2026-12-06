using System.Data;
using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Providers.Fx;
using KorridorX.Services.Providers;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

public sealed record HouseSendExecutionAssessment(string Outcome, decimal? CurrentProviderRate = null,
    decimal? WorstCaseNetUplift = null, DateTime? CheckedAtUtc = null, bool ProviderWalletChecked = false)
{
    // Observations are not executable quotes or external reservations. No caller
    // is permitted to trade or dispatch a payout on this result alone.
    public bool ExecutionAllowed => false;
    internal HouseSendAssessmentEvidence? Evidence { get; init; }
}

internal sealed record HouseSendAssessmentEvidence(SendLiquidityPreview Preview, decimal ProviderRate,
    string ProviderCode, Guid ConfigId, long Revision, string ConnectionKey, string? RateId,
    int DestinationDecimals, DateTime ValidUntilUtc, HouseSendPayoutPin? Pin);

// D1B2B: dormant preflight. No registration, HTTP endpoint, matching or payout
// submission. Provider adapters may write their ordinary request audit logs.
public sealed class HouseSendExecutionAssessmentService(AppDbContext db,
    IEnumerable<IFxRateProvider> providers, IProviderPayoutLiquidityService liquidity)
{
    public static readonly TimeSpan MaximumCheckAge = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaximumProviderTimestampAge = TimeSpan.FromSeconds(60);

    private sealed record Candidate(SendLiquidityPreview Preview, string ProviderCode, Guid ConfigId,
        long Revision, string ConnectionKey, string? RateId, int DestinationDecimals, HouseSendPayoutPin? Pin);

    public Task<HouseSendExecutionAssessment> AssessAsync(Guid transferId, string expectedPayoutWalletId,
        decimal estimatedAdditionalCost, decimal minimumBenefit, decimal payoutFeeAllowance,
        CancellationToken ct = default) => AssessCoreAsync(transferId, expectedPayoutWalletId,
            estimatedAdditionalCost, minimumBenefit, payoutFeeAllowance, null, null, null, ct);

    internal Task<HouseSendExecutionAssessment> AssessPinnedAsync(Guid transferId, Guid payoutId,
        string expectedPayoutWalletId, string environment, string connectionKey,
        decimal estimatedAdditionalCost, decimal minimumBenefit, decimal payoutFeeAllowance, CancellationToken ct)
    {
        if (payoutId == Guid.Empty || string.IsNullOrWhiteSpace(environment) || string.IsNullOrWhiteSpace(connectionKey))
            return Task.FromResult(new HouseSendExecutionAssessment("InvalidInputs"));
        return AssessCoreAsync(transferId, expectedPayoutWalletId, estimatedAdditionalCost, minimumBenefit,
            payoutFeeAllowance, payoutId, environment, connectionKey, ct);
    }

    private async Task<HouseSendExecutionAssessment> AssessCoreAsync(Guid transferId, string expectedPayoutWalletId,
        decimal estimatedAdditionalCost, decimal minimumBenefit, decimal payoutFeeAllowance,
        Guid? payoutId, string? environment, string? connectionKey, CancellationToken ct)
    {
        if (transferId == Guid.Empty || string.IsNullOrWhiteSpace(expectedPayoutWalletId) ||
            estimatedAdditionalCost < 0m || minimumBenefit <= 0m || payoutFeeAllowance < 0m ||
            estimatedAdditionalCost < payoutFeeAllowance)
            return new("InvalidInputs");
        // Keep the entire preflight outside the caller's financial transaction.
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.Entries().Any())
            throw new InvalidOperationException("A fresh database scope is required for house Send assessment.");
        var initial = await ReadCandidateAsync(transferId, estimatedAdditionalCost, minimumBenefit, payoutId, expectedPayoutWalletId, environment, connectionKey, ct);
        if (initial is null) return new("NoEligibleCandidate");
        var adapters = providers.Where(x => string.Equals(x.ProviderCode, initial.ProviderCode,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (adapters.Length != 1 || !adapters[0].IsAvailable || adapters[0].ConnectionKey != initial.ConnectionKey)
            return new("ProviderConnectionNotVerified");
        var provider = adapters[0];
        var started = DateTime.UtcNow;
        try
        {
            var rate = await provider.GetRateAsync(initial.Preview.SourceCurrency,
                initial.Preview.DestinationCurrency, initial.RateId, ct);
            if (!IsCurrentRate(rate, initial.Preview.SourceCurrency, initial.Preview.DestinationCurrency,
                    initial.ConnectionKey, initial.RateId, started, DateTime.UtcNow))
                return new("CurrentRateNotVerified");
            if (!TryAssessBenefit(initial.Preview, rate.Rate, initial.DestinationDecimals, out var uplift))
                return new("CurrentRateNotFavourable", rate.Rate, uplift);

            // Require the payout fee allowance to be covered by estimated costs above.
            // No fake payout ID, no wallet selection write and no default-wallet
            // fallback. The caller must supply the exact intended payout wallet.
            await liquidity.EnsureAvailableAsync(initial.ProviderCode, initial.Preview.DestinationCurrency,
                initial.Preview.RecipientAmount + payoutFeeAllowance, expectedPayoutWalletId, ct);

            // Provider calls are outside database transactions. Re-read the
            // eligible transfer, house-order absence, configuration and depth.
            var current = await ReadCandidateAsync(transferId, estimatedAdditionalCost, minimumBenefit, payoutId, expectedPayoutWalletId, environment, connectionKey, ct);
            var now = DateTime.UtcNow;
            if (current is null || current.ConfigId != initial.ConfigId || current.Revision != initial.Revision ||
                current.ConnectionKey != initial.ConnectionKey || current.RateId != initial.RateId ||
                current.ProviderCode != initial.ProviderCode || current.DestinationDecimals != initial.DestinationDecimals || current.Pin != initial.Pin ||
                current.Preview.SourceCurrency != initial.Preview.SourceCurrency ||
                current.Preview.DestinationCurrency != initial.Preview.DestinationCurrency ||
                current.Preview.SourceAmount != initial.Preview.SourceAmount ||
                current.Preview.RecipientAmount != initial.Preview.RecipientAmount ||
                current.Preview.SavedProviderRate != initial.Preview.SavedProviderRate ||
                current.Preview.SavedCustomerRate != initial.Preview.SavedCustomerRate ||
                !provider.IsAvailable || provider.ConnectionKey != initial.ConnectionKey ||
                !IsCurrentRate(rate, initial.Preview.SourceCurrency, initial.Preview.DestinationCurrency,
                    initial.ConnectionKey, initial.RateId, started, now))
                return new("AssessmentChangedOrExpired");
            if (!TryAssessBenefit(current.Preview, rate.Rate, current.DestinationDecimals, out uplift))
                return new("CurrentRateNotFavourable", rate.Rate, uplift);
            var validUntil = started.Add(MaximumCheckAge);
            if (rate.ProviderTimestampUtc is DateTime providerTimestamp &&
                providerTimestamp.Add(MaximumProviderTimestampAge) < validUntil)
                validUntil = providerTimestamp.Add(MaximumProviderTimestampAge);
            if (validUntil <= now) return new("AssessmentChangedOrExpired");
            return new("CurrentChecksPassed", rate.Rate, uplift, now, true)
            {
                Evidence = new(current.Preview, rate.Rate, current.ProviderCode, current.ConfigId,
                    current.Revision, current.ConnectionKey, current.RateId, current.DestinationDecimals, validUntil, current.Pin)
            };
        }
        catch (Exception ex) when (ex is ProviderIntegrationException or HttpRequestException or
            InvalidOperationException or OverflowException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Never return provider exceptions or identifiers to an eventual UI.
            // Caller cancellation still propagates; failed reads never authorize routing.
            return new("ProviderOrAssessmentUnavailable");
        }
    }

    private async Task<Candidate?> ReadCandidateAsync(Guid transferId, decimal costs, decimal benefit,
        Guid? payoutId, string walletId, string? environment, string? connectionKey, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var orderId = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
        if (await db.TradeOrders.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == orderId, ct))
            return null;
        HouseSendPayoutPin? pin = null;
        if (payoutId.HasValue)
        {
            var transfer = await db.Transfers.AsNoTracking().Include(x => x.CustomerProfile)
                .SingleOrDefaultAsync(x => x.Id == transferId && !x.IsDeleted, ct);
            if (transfer is null) return null;
            pin = await HouseSendPayoutHandoff.ReadPendingAsync(db, transfer, ct, payoutId, walletId, environment, connectionKey);
            if (pin is null) return null;
        }
        var preview = await SendLiquidityPreviewService.AssessInTransactionAsync(db, transferId, costs, benefit, ct, pin);
        if (preview is null || preview.Assessment.Outcome != "IndicativeCandidate") return null;
        var providerCode = await db.Transfers.AsNoTracking().Where(x => x.Id == transferId && !x.IsDeleted)
            .Select(x => x.ProviderCode).SingleAsync(ct);
        var config = await db.FxProviderRateConfigurations.AsNoTracking().SingleOrDefaultAsync(x =>
            !x.IsDeleted && x.IsActive && x.SourceCurrencyCode == preview.SourceCurrency &&
            x.DestinationCurrencyCode == preview.DestinationCurrency, ct);
        if (config is null || string.IsNullOrWhiteSpace(config.ActivatedConnectionKey) ||
            !string.Equals(providerCode, config.ProviderCode, StringComparison.OrdinalIgnoreCase)) return null;
        var decimals = await db.Assets.AsNoTracking().Where(x => x.Code == preview.DestinationCurrency &&
            x.IsSupported && x.WithdrawalEnabled).Select(x => (int?)x.DecimalPlaces).SingleOrDefaultAsync(ct);
        if (decimals is null or < 0 or > 18) return null;
        return new(preview, providerCode, config.Id, config.Revision, config.ActivatedConnectionKey,
            config.ProviderRateId, decimals.Value, pin);
    }

    public static bool IsCurrentRate(FxProviderRate rate, string source, string destination,
        string connectionKey, string? rateId, DateTime started, DateTime now)
    {
        return rate.SourceCurrencyCode == source && rate.DestinationCurrencyCode == destination &&
            rate.ConnectionKey == connectionKey && !string.IsNullOrWhiteSpace(connectionKey) &&
            !string.IsNullOrWhiteSpace(rate.ProviderRateId) &&
            (string.IsNullOrWhiteSpace(rateId) || rate.ProviderRateId == rateId) &&
            rate.Rate > 0m && rate.SendEnabled && rate.RequestLogId != Guid.Empty &&
            rate.RequestedAtUtc >= started && rate.ReceivedAtUtc >= rate.RequestedAtUtc &&
            rate.ReceivedAtUtc <= now && now - started <= MaximumCheckAge &&
            (rate.ProviderTimestampUtc is not DateTime timestamp ||
                timestamp <= now && now - timestamp <= MaximumProviderTimestampAge);
    }

    public static bool TryAssessBenefit(SendLiquidityPreview preview, decimal providerRate, int decimals,
        out decimal uplift)
    {
        uplift = 0m;
        if (preview.Assessment.Outcome != "IndicativeCandidate" || preview.SourceAmount <= 0m ||
            preview.RecipientAmount <= 0m || preview.MinimumBenefit <= 0m || providerRate <= 0m ||
            preview.Assessment.EstimatedAdditionalCost < 0m || decimals is < 0 or > 18) return false;
        try
        {
            var scale = 1m;
            for (var i = 0; i < decimals; i++) scale *= 10m;
            var benchmark = decimal.Ceiling(preview.SourceAmount * providerRate * scale) / scale;
            var proceeds = preview.Assessment.WorstPriceProceeds - preview.Assessment.EstimatedAdditionalCost;
            uplift = proceeds - benchmark;
            return uplift >= preview.MinimumBenefit && proceeds - preview.RecipientAmount >= preview.MinimumBenefit;
        }
        catch (OverflowException) { return false; }
    }
}
