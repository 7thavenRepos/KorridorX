using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace KorridorX.Tests;

/// <summary>CI-only disposable-PostgreSQL gate for the unchanged advisory-lock provisioning boundary. Never run with an existing user database.</summary>
[Collection(ReleaseCandidateDatabaseCollection.Name)]
public sealed class ConsumerUsdIdentificationDatabaseTests(ReleaseCandidateDatabaseFixture fixture)
{
    [DatabaseIntegrationFact]
    public async Task Explicit_identification_then_separate_setup_creates_once_and_pending_recovery_does_not_recollect()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await using var s = await ConsumerUsdIdentificationTestContext.Create(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        var missing = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("ActionRequired", missing.Status); Assert.NotNull(missing.Identification);
        Assert.Equal(0, s.Api.Creates);
        await s.Submit();
        Assert.Empty(await s.Db.WalletDepositAccounts.Where(x => x.FinancialAccountId == s.Wallet.Id).ToListAsync());
        var started = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("Pending", started.Status); Assert.Null(started.Identification); Assert.Equal(1, s.Api.Creates);
        var reads = s.Api.Reads;
        s.Api.Presence = BlaaizTinPresence.Unknown;
        s.Api.Ready = true;
        var ready = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("Ready", ready.Status); Assert.True(ready.Account!.Instructions.IsReady);
        Assert.Equal(started.Account!.Id, ready.Account.Id);
        Assert.Equal(reads, s.Api.Reads); Assert.Equal(1, s.Api.Updates); Assert.Equal(1, s.Api.Creates); Assert.Equal(1, s.Api.Lookups);
        Assert.Single(await s.Db.WalletDepositAccounts.Where(x => x.FinancialAccountId == s.Wallet.Id).ToListAsync());
        await AssertNoMoneyMovement(s);
    }

    [DatabaseIntegrationFact]
    public async Task Uncertain_account_creation_remains_lookup_only_even_when_provider_identifier_is_unknown()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await using var s = await ConsumerUsdIdentificationTestContext.Create(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        s.Api.Presence = BlaaizTinPresence.Present;
        s.Api.CreateError = new TaskCanceledException("simulated account-creation timeout");
        var uncertain = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("Pending", uncertain.Status); Assert.False(uncertain.CanRetry);
        var reads = s.Api.Reads;
        s.Api.CreateError = null; s.Api.Presence = BlaaizTinPresence.Missing; s.Api.Ready = true;
        Assert.Null(await s.GetIdentification());
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        var recovered = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("Ready", recovered.Status); Assert.Null(recovered.Identification);
        Assert.Equal(reads, s.Api.Reads); Assert.Equal(0, s.Api.Updates); Assert.Equal(1, s.Api.Creates); Assert.Equal(1, s.Api.Lookups);
        Assert.Equal(uncertain.Account!.Id, recovered.Account!.Id);
        await AssertNoMoneyMovement(s);
    }

    [DatabaseIntegrationFact]
    public async Task Explicit_rejection_rechecks_identification_then_looks_up_before_any_creation_retry()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await using var s = await ConsumerUsdIdentificationTestContext.Create(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        s.Api.Presence = BlaaizTinPresence.Present;
        s.Api.CreateError = new ProviderIntegrationException("simulated missing provider field", 422);
        var rejected = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("ActionRequired", rejected.Status); Assert.False(rejected.CanRetry);
        Assert.True(rejected.Account!.CanRetry); Assert.Equal(1, s.Api.Creates);
        s.Api.Presence = BlaaizTinPresence.Missing;
        var missing = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.NotNull(missing.Identification); Assert.False(missing.CanRetry); Assert.True(missing.Account!.CanRetry);
        Assert.Equal(1, s.Api.Creates);
        await s.Submit();
        s.Api.CreateError = null; s.Api.Ready = true;
        var recovered = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("Ready", recovered.Status);
        Assert.Equal(rejected.Account.Id, recovered.Account!.Id);
        Assert.Equal(1, s.Api.Creates); Assert.Equal(1, s.Api.Lookups); Assert.Equal(1, s.Api.Updates);
        await AssertNoMoneyMovement(s);
    }

    private static async Task AssertNoMoneyMovement(ConsumerUsdIdentificationTestContext s)
    {
        Assert.Empty(await s.Db.Collections.Where(x => x.FinancialAccountId == s.Wallet.Id).ToListAsync());
        Assert.Empty(await s.Db.LedgerPostings.Where(x => x.FinancialAccountId == s.Wallet.Id).ToListAsync());
        await s.Db.Entry(s.Wallet).ReloadAsync();
        Assert.Equal(0m, s.Wallet.SettledBalance); Assert.Equal(0m, s.Wallet.AvailableBalance);
        var profile = await s.Db.CustomerProfiles.AsNoTracking().SingleAsync(x => x.Id == s.Profile.Id);
        Assert.DoesNotContain(ConsumerUsdIdentificationTestContext.Identifier, System.Text.Json.JsonSerializer.Serialize(profile));
        Assert.DoesNotContain(ConsumerUsdIdentificationTestContext.Identifier,
            (await s.Db.ProviderCustomers.AsNoTracking().SingleAsync(x => x.Id == s.Mapping.Id)).MetadataJson ?? "");
    }
}
