using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.Fx;
using KorridorX.Providers.Fx;
using KorridorX.Services.Fx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KorridorX.Services.Compliance;

// A reference valuation is a price-only read. It never submits an FX trade or
// payout, and it deliberately uses the provider rate rather than customer markup.
public sealed class ComplianceDailyLimitValuationProvider(
    AppDbContext db,
    ILiveFxRateService liveRates,
    IEnumerable<IFxRateProvider> providers,
    IOptions<ComplianceDailyLimitOptions> options) : IComplianceDailyLimitValuationProvider
{
    public async Task<ComplianceDailyLimitValuation> GetAsync(string source, string reference,
        DateTime utcNow, CancellationToken ct = default)
    {
        RequireUtc(utcNow);
        source = Normalize(source);
        reference = Normalize(reference);
        if (source == reference)
            return new(source, reference, 1m, null, null, "IDENTITY");

        // The existing FX publisher saves its scoped unit of work. Preparing a
        // price must not accidentally commit the caller's unaccepted money work.
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Prepare reference pricing before starting financial changes or a transaction.");

        return await liveRates.UseFreshRateAsync(source, reference, FxRateUse.Valuation,
            async (rate, observationId, token) =>
            {
                // The FX service adds the observation before this callback and
                // saves it afterwards. FindAsync includes that local Added row.
                var observation = await db.FxRateObservations.FindAsync([observationId], token)
                    ?? throw Invalid();
                if (rate.FxRateObservationId != observationId ||
                    rate.FxProviderRateConfigurationId != observation.ConfigurationId ||
                    rate.SourceCurrencyCode != source || rate.DestinationCurrencyCode != reference ||
                    rate.ProviderRate != observation.ProviderRate ||
                    observation.SourceCurrencyCode != source ||
                    observation.DestinationCurrencyCode != reference ||
                    observation.Purpose != nameof(FxRateUse.Valuation))
                    throw Invalid();
                ValidateStaticObservation(observation);
                return new ComplianceDailyLimitValuation(source, reference, observation.ProviderRate,
                    observation.Id, observation.ProviderTimestampUtc ?? observation.ReceivedAtUtc,
                    RateSource(observation));
            }, ct);
    }

    public async Task ValidateAsync(ComplianceDailyLimitValuation valuation, DateTime utcNow,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(valuation);
        RequireUtc(utcNow);
        var source = Normalize(valuation.SourceCurrencyCode);
        var reference = Normalize(valuation.ReferenceCurrencyCode);
        if (source != valuation.SourceCurrencyCode || reference != valuation.ReferenceCurrencyCode)
            throw Invalid();
        if (source == reference)
        {
            if (valuation.Rate != 1m || valuation.ObservationId is not null ||
                valuation.ObservedAtUtc is not null || valuation.RateSource != "IDENTITY")
                throw Invalid();
            return;
        }
        if (valuation.ObservationId is not Guid observationId || observationId == Guid.Empty ||
            valuation.ObservedAtUtc is not DateTime observedAt || observedAt.Kind != DateTimeKind.Utc ||
            observedAt > utcNow)
            throw Invalid();

        var observation = await db.FxRateObservations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == observationId, ct) ?? throw Invalid();
        ValidateStaticObservation(observation);
        if (observation.SourceCurrencyCode != source || observation.DestinationCurrencyCode != reference ||
            observation.Purpose != nameof(FxRateUse.Valuation) ||
            observation.ProviderRate != valuation.Rate ||
            (observation.ProviderTimestampUtc ?? observation.ReceivedAtUtc) != observedAt ||
            RateSource(observation) != valuation.RateSource)
            throw Invalid();

        var maxAge = options.Value.MaxFxAgeSeconds;
        if (maxAge is < 5 or > 300) throw Invalid();
        var earliest = utcNow.AddSeconds(-maxAge);
        if (observedAt < earliest || observation.RequestedAtUtc < earliest ||
            observation.ReceivedAtUtc < earliest || observation.RequestedAtUtc > utcNow ||
            observation.ReceivedAtUtc > utcNow ||
            observation.ProviderTimestampUtc is DateTime providerAt &&
                (providerAt < earliest || providerAt > utcNow))
            throw Invalid();

        // Hold configuration/pair eligibility through the caller's acceptance
        // commit. Revalidation never performs provider HTTP inside that transaction.
        var lockRows = db.Database.IsRelational() && db.Database.CurrentTransaction is not null;
        if (lockRows)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"FxProviderRateConfigurations\" WHERE \"Id\" = {observation.ConfigurationId} FOR SHARE", ct);
        var config = await db.FxProviderRateConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == observation.ConfigurationId && !x.IsDeleted && x.IsActive, ct)
            ?? throw Invalid();
        if (config.Revision != observation.ConfigurationRevision ||
            config.SourceCurrencyCode != source || config.DestinationCurrencyCode != reference ||
            config.ProviderCode != observation.ProviderCode ||
            config.ActivatedConnectionKey != observation.ConnectionKey ||
            !string.IsNullOrWhiteSpace(config.ProviderRateId) && config.ProviderRateId != observation.ProviderRateId)
            throw Invalid();
        var installed = providers.Where(x => string.Equals(x.ProviderCode, config.ProviderCode,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (installed.Length != 1 || !installed[0].IsAvailable ||
            installed[0].ConnectionKey != observation.ConnectionKey)
            throw Invalid();

        await ValidatePairAsync(config, lockRows, ct);
        if (await db.Assets.AsNoTracking().CountAsync(x =>
                (x.Code == source || x.Code == reference) && x.IsSupported, ct) != 2)
            throw Invalid();
    }

    private async Task ValidatePairAsync(FxProviderRateConfiguration config, bool lockRows, CancellationToken ct)
    {
        if (config.InstantPairId is Guid instantId && config.MarketplacePairId is null)
        {
            if (lockRows)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"InstantPairs\" WHERE \"Id\" = {instantId} FOR SHARE", ct);
            if (!await db.InstantPairs.AsNoTracking().AnyAsync(x => x.Id == instantId && !x.IsDeleted &&
                    x.Status == InstantPairStatus.Active && x.SourceAssetCode == config.SourceCurrencyCode &&
                    x.DestinationAssetCode == config.DestinationCurrencyCode, ct))
                throw Invalid();
        }
        else if (config.MarketplacePairId is Guid marketplaceId && config.InstantPairId is null)
        {
            if (lockRows)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"MarketplacePairs\" WHERE \"Id\" = {marketplaceId} FOR SHARE", ct);
            if (!await db.MarketplacePairs.AsNoTracking().AnyAsync(x => x.Id == marketplaceId && !x.IsDeleted &&
                    x.Status == MarketplacePairStatus.Active && x.BaseAssetCode == config.SourceCurrencyCode &&
                    x.QuoteAssetCode == config.DestinationCurrencyCode, ct))
                throw Invalid();
        }
        else throw Invalid();
    }

    private static void ValidateStaticObservation(FxRateObservation observation)
    {
        if (observation.Id == Guid.Empty || observation.ConfigurationId == Guid.Empty ||
            observation.ConfigurationRevision < 1 || observation.ProviderRequestLogId is null ||
            observation.ProviderRequestLogId == Guid.Empty ||
            string.IsNullOrWhiteSpace(observation.ProviderCode) || observation.ProviderCode.Length > 50 ||
            string.IsNullOrWhiteSpace(observation.ProviderRateId) ||
            string.IsNullOrWhiteSpace(observation.ConnectionKey) ||
            observation.RequestedAtUtc.Kind != DateTimeKind.Utc ||
            observation.ReceivedAtUtc.Kind != DateTimeKind.Utc ||
            observation.ProviderTimestampUtc is DateTime timestamp && timestamp.Kind != DateTimeKind.Utc ||
            observation.ReceivedAtUtc < observation.RequestedAtUtc)
            throw Invalid();
        try { _ = ComplianceDailyLimitMath.ToReferenceAmount(1m, observation.ProviderRate); }
        catch (ArgumentOutOfRangeException) { throw Invalid(); }
    }

    private static string RateSource(FxRateObservation observation) => observation.ProviderCode + ":PROVIDER";

    private static string Normalize(string value)
    {
        var code = value?.Trim().ToUpperInvariant() ?? "";
        if (code.Length is < 2 or > 20 || code.Any(x => !(x is >= 'A' and <= 'Z' or >= '0' and <= '9')))
            throw Invalid();
        return code;
    }

    private static void RequireUtc(DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc) throw Invalid();
    }

    private static InvalidOperationException Invalid() =>
        new("Fresh reference-currency pricing could not be verified. Please retry.");
}
