using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.Fx;
using KorridorX.Models.Lookups;
using KorridorX.Models.Marketplace;
using KorridorX.Providers.Fx;
using KorridorX.Services.Compliance;
using KorridorX.Services.Fx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace KorridorX.Tests;

public sealed class ComplianceDailyLimitValuationProviderTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 13, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Identity_rate_needs_no_live_read_or_provider_observation()
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = await fixture.Db.FxRateObservations.CountAsync();
        var result = await fixture.Service.GetAsync("usd", "USD", Now);
        Assert.Equal(new ComplianceDailyLimitValuation("USD", "USD", 1m, null, null, "IDENTITY"), result);
        await fixture.Service.ValidateAsync(result, Now);
        Assert.Equal(0, fixture.Live.Calls);
        Assert.Equal(before, await fixture.Db.FxRateObservations.CountAsync());
    }

    [Fact]
    public async Task Cross_currency_reads_live_valuation_and_freezes_provider_rate_not_customer_markup()
    {
        await using var fixture = await Fixture.CreateAsync();
        var result = await fixture.Service.GetAsync("NGN", "USD", Now);
        Assert.Equal(1, fixture.Live.Calls);
        Assert.Equal(FxRateUse.Valuation, fixture.Live.Use);
        Assert.Equal(("NGN", "USD"), fixture.Live.Pair);
        Assert.Equal(0.01m, result.Rate);
        Assert.NotEqual(0.0098m, result.Rate);
        Assert.Equal(fixture.Live.LastObservation!.Id, result.ObservationId);
        Assert.Equal(Now.AddSeconds(-2), result.ObservedAtUtc);
        Assert.Equal("FixtureFx:PROVIDER", result.RateSource);
        Assert.Equal(2, await fixture.Db.FxRateObservations.CountAsync());
        await fixture.Service.ValidateAsync(result, Now);
        Assert.Equal(1, fixture.Live.Calls); // Revalidation never reads the provider.
    }

    [Fact]
    public async Task Missing_provider_timestamp_uses_exact_received_time_without_fabricating_provider_time()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Observation.ProviderTimestampUtc = null;
        await fixture.Db.SaveChangesAsync();
        var valuation = fixture.Valuation() with { ObservedAtUtc = fixture.Observation.ReceivedAtUtc };
        await fixture.Service.ValidateAsync(valuation, Now);
        Assert.Equal(Now.AddSeconds(-1), valuation.ObservedAtUtc);
        Assert.Null((await fixture.Db.FxRateObservations.AsNoTracking().SingleAsync()).ProviderTimestampUtc);
    }

    [Theory]
    [InlineData("rate")]
    [InlineData("observation-id")]
    [InlineData("inverse-direction")]
    [InlineData("observed-time")]
    [InlineData("source-label")]
    public async Task Prepared_valuation_must_match_persisted_evidence_exactly(string change)
    {
        await using var fixture = await Fixture.CreateAsync();
        var valuation = fixture.Valuation();
        valuation = change switch
        {
            "rate" => valuation with { Rate = 0.0098m },
            "observation-id" => valuation with { ObservationId = Guid.NewGuid() },
            "inverse-direction" => valuation with { SourceCurrencyCode = "USD", ReferenceCurrencyCode = "NGN" },
            "observed-time" => valuation with { ObservedAtUtc = Now.AddSeconds(-3) },
            _ => valuation with { RateSource = "FixtureFx:CUSTOMER" }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ValidateAsync(valuation, Now));
        Assert.Equal(0, fixture.Live.Calls);
    }

    [Theory]
    [InlineData("requested-stale")]
    [InlineData("received-stale")]
    [InlineData("provider-stale")]
    [InlineData("provider-future")]
    [InlineData("received-future")]
    [InlineData("requested-no-zone")]
    [InlineData("received-local")]
    [InlineData("provider-no-zone")]
    [InlineData("received-before-request")]
    public async Task Timestamp_evidence_must_be_fresh_ordered_UTC_and_never_future(string change)
    {
        await using var fixture = await Fixture.CreateAsync();
        var observation = fixture.Observation;
        switch (change)
        {
            case "requested-stale": observation.RequestedAtUtc = Now.AddSeconds(-61); break;
            case "received-stale":
                observation.RequestedAtUtc = Now.AddSeconds(-62);
                observation.ReceivedAtUtc = Now.AddSeconds(-61); break;
            case "provider-stale": observation.ProviderTimestampUtc = Now.AddSeconds(-61); break;
            case "provider-future": observation.ProviderTimestampUtc = Now.AddTicks(1); break;
            case "received-future": observation.ReceivedAtUtc = Now.AddTicks(1); break;
            case "requested-no-zone": observation.RequestedAtUtc = DateTime.SpecifyKind(observation.RequestedAtUtc, DateTimeKind.Unspecified); break;
            case "received-local": observation.ReceivedAtUtc = DateTime.SpecifyKind(observation.ReceivedAtUtc, DateTimeKind.Local); break;
            case "provider-no-zone": observation.ProviderTimestampUtc = DateTime.SpecifyKind(Now.AddSeconds(-2), DateTimeKind.Unspecified); break;
            case "received-before-request": observation.ReceivedAtUtc = observation.RequestedAtUtc.AddTicks(-1); break;
        }
        // EF's DateTime comparer compares ticks, so a Kind-only fixture change
        // must be marked explicitly to test what the persisted read returns.
        fixture.Db.Entry(observation).Property(x => x.RequestedAtUtc).IsModified = true;
        fixture.Db.Entry(observation).Property(x => x.ReceivedAtUtc).IsModified = true;
        fixture.Db.Entry(observation).Property(x => x.ProviderTimestampUtc).IsModified = true;
        await fixture.Db.SaveChangesAsync();
        var persisted = await fixture.Db.FxRateObservations.AsNoTracking().SingleAsync();
        if (change == "requested-no-zone") Assert.Equal(DateTimeKind.Unspecified, persisted.RequestedAtUtc.Kind);
        if (change == "received-local") Assert.Equal(DateTimeKind.Local, persisted.ReceivedAtUtc.Kind);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ValidateAsync(fixture.Valuation(), Now));
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("revision")]
    [InlineData("connection")]
    [InlineData("provider")]
    [InlineData("selected-rate")]
    [InlineData("pair-removed")]
    [InlineData("pair-disabled")]
    [InlineData("pair-reversed")]
    [InlineData("asset-disabled")]
    public async Task Active_configuration_pair_assets_and_connection_are_rechecked_at_acceptance(string change)
    {
        await using var fixture = await Fixture.CreateAsync();
        switch (change)
        {
            case "inactive": fixture.Config.IsActive = false; break;
            case "revision": fixture.Config.Revision++; break;
            case "connection": fixture.Config.ActivatedConnectionKey = "changed"; break;
            case "provider": fixture.Config.ProviderCode = "OtherProvider"; break;
            case "selected-rate": fixture.Config.ProviderRateId = "other-rate"; break;
            case "pair-removed": fixture.Config.MarketplacePairId = null; break;
            case "pair-disabled": fixture.Pair.Status = MarketplacePairStatus.Paused; break;
            case "pair-reversed": fixture.Pair.BaseAssetCode = "USD"; fixture.Pair.QuoteAssetCode = "NGN"; break;
            case "asset-disabled": (await fixture.Db.Assets.SingleAsync(x => x.Code == "USD")).IsSupported = false; break;
        }
        await fixture.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ValidateAsync(fixture.Valuation(), Now));
    }

    [Theory]
    [InlineData("rotated")]
    [InlineData("unavailable")]
    public async Task Installed_provider_state_is_rechecked_without_HTTP(string change)
    {
        await using var fixture = await Fixture.CreateAsync();
        if (change == "rotated") fixture.Provider.ConnectionKey = "rotated";
        else fixture.Provider.IsAvailable = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ValidateAsync(fixture.Valuation(), Now));
        Assert.Equal(0, fixture.Live.Calls);
        Assert.Equal(0, fixture.Provider.DirectCalls);
    }

    [Theory]
    [InlineData("purpose")]
    [InlineData("audit-evidence")]
    [InlineData("zero-rate")]
    [InlineData("wrong-pair")]
    public async Task Observation_needs_valuation_provenance_and_valid_provider_evidence(string change)
    {
        await using var fixture = await Fixture.CreateAsync();
        switch (change)
        {
            case "purpose": fixture.Observation.Purpose = nameof(FxRateUse.Transfer); break;
            case "audit-evidence": fixture.Observation.ProviderRequestLogId = null; break;
            case "zero-rate": fixture.Observation.ProviderRate = 0m; break;
            case "wrong-pair": fixture.Observation.DestinationCurrencyCode = "CAD"; break;
        }
        await fixture.Db.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Service.ValidateAsync(fixture.Valuation(), Now));
        Assert.DoesNotContain(fixture.Provider.ConnectionKey, error.Message);
    }

    [Fact]
    public async Task Live_callback_cannot_substitute_customer_rate_or_another_observation()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Live.ChangeRate = rate => rate.ProviderRate = rate.CustomerRate;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync("NGN", "USD", Now));
        Assert.Equal(1, fixture.Live.Calls);
    }

    [Fact]
    public async Task Pending_caller_changes_are_never_flushed_by_live_reference_pricing()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Pair.MinimumOrderQuantity = 25m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync("NGN", "USD", Now));
        Assert.Equal(0, fixture.Live.Calls);
        Assert.Equal(EntityState.Modified, fixture.Db.Entry(fixture.Pair).State);
    }

    [Theory]
    [InlineData("rate")]
    [InlineData("observation")]
    [InlineData("time")]
    [InlineData("source")]
    public async Task Identity_cannot_smuggle_provider_evidence_or_an_arbitrary_rate(string change)
    {
        await using var fixture = await Fixture.CreateAsync();
        var valuation = new ComplianceDailyLimitValuation("USD", "USD", 1m, null, null, "IDENTITY");
        valuation = change switch
        {
            "rate" => valuation with { Rate = 2m },
            "observation" => valuation with { ObservationId = fixture.Observation.Id },
            "time" => valuation with { ObservedAtUtc = Now },
            _ => valuation with { RateSource = "FixtureFx:PROVIDER" }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ValidateAsync(valuation, Now));
        Assert.Equal(0, fixture.Live.Calls);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public AppDbContext Db { get; private init; } = null!;
        public FxProviderRateConfiguration Config { get; private init; } = null!;
        public MarketplacePair Pair { get; private init; } = null!;
        public FxRateObservation Observation { get; private init; } = null!;
        public FakeProvider Provider { get; private init; } = null!;
        public FakeLiveRates Live { get; private init; } = null!;
        public ComplianceDailyLimitValuationProvider Service => new(Db, Live, [Provider],
            Options.Create(new ComplianceDailyLimitOptions { MaxFxAgeSeconds = 60 }));
        public ComplianceDailyLimitValuation Valuation() => new("NGN", "USD", Observation.ProviderRate,
            Observation.Id, Observation.ProviderTimestampUtc ?? Observation.ReceivedAtUtc, "FixtureFx:PROVIDER");

        public static async Task<Fixture> CreateAsync()
        {
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
            var provider = new FakeProvider();
            var pair = new MarketplacePair { Code = "NGN/USD", BaseAssetCode = "NGN",
                QuoteAssetCode = "USD", Status = MarketplacePairStatus.Active };
            var config = new FxProviderRateConfiguration { MarketplacePairId = pair.Id,
                SourceCurrencyCode = "NGN", DestinationCurrencyCode = "USD", ProviderCode = provider.ProviderCode,
                ProviderRateId = "fixture-rate", ActivatedConnectionKey = provider.ConnectionKey,
                Revision = 2, IsActive = true };
            var observation = ObservationFor(config, provider);
            db.Assets.AddRange(new Asset { Code = "NGN", IsSupported = true },
                new Asset { Code = "USD", IsSupported = true });
            db.MarketplacePairs.Add(pair);
            db.FxProviderRateConfigurations.Add(config);
            db.FxRateObservations.Add(observation);
            await db.SaveChangesAsync();
            return new Fixture { Db = db, Config = config, Pair = pair, Observation = observation,
                Provider = provider, Live = new FakeLiveRates(db, config, provider) };
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static FxRateObservation ObservationFor(FxProviderRateConfiguration config, FakeProvider provider) => new()
    {
        ConfigurationId = config.Id, ConfigurationRevision = config.Revision,
        ProviderCode = provider.ProviderCode, ConnectionKey = provider.ConnectionKey,
        ProviderRateId = "fixture-rate", SourceCurrencyCode = "NGN", DestinationCurrencyCode = "USD",
        ProviderRate = 0.01m, CustomerRate = 0.0098m, MarkupPercentage = 2m,
        RequestedAtUtc = Now.AddSeconds(-2), ReceivedAtUtc = Now.AddSeconds(-1),
        ProviderTimestampUtc = Now.AddSeconds(-2), ProviderRequestLogId = Guid.NewGuid(),
        Purpose = nameof(FxRateUse.Valuation), SendEnabled = false, SwapEnabled = false
    };

    private sealed class FakeLiveRates(AppDbContext db, FxProviderRateConfiguration config, FakeProvider provider)
        : ILiveFxRateService
    {
        public int Calls { get; private set; }
        public FxRateUse Use { get; private set; }
        public (string Source, string Reference) Pair { get; private set; }
        public FxRateObservation? LastObservation { get; private set; }
        public Action<ExchangeRate>? ChangeRate { get; set; }
        public async Task<T> UseFreshRateAsync<T>(string source, string destination, FxRateUse use,
            Func<ExchangeRate, Guid, CancellationToken, Task<T>> consume, CancellationToken ct = default)
        {
            Calls++; Use = use; Pair = (source, destination);
            var observation = ObservationFor(config, provider);
            db.FxRateObservations.Add(observation);
            LastObservation = observation;
            var rate = new ExchangeRate { SourceCurrencyCode = source, DestinationCurrencyCode = destination,
                FxRateObservationId = observation.Id, FxProviderRateConfigurationId = config.Id,
                ProviderRate = observation.ProviderRate, CustomerRate = observation.CustomerRate };
            ChangeRate?.Invoke(rate);
            var result = await consume(rate, observation.Id, ct);
            await db.SaveChangesAsync(ct);
            return result;
        }
    }

    private sealed class FakeProvider : IFxRateProvider
    {
        public string ProviderCode => "FixtureFx";
        public string ConnectionKey { get; set; } = new('a', 64);
        public bool IsAvailable { get; set; } = true;
        public int DirectCalls { get; private set; }
        public Task<FxProviderRate> GetRateAsync(string sourceCurrencyCode, string destinationCurrencyCode,
            string? providerRateId = null, CancellationToken ct = default)
        {
            DirectCalls++;
            throw new InvalidOperationException("The valuation adapter must reuse the existing live FX service.");
        }
    }
}
