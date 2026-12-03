using System.Reflection;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Identity;
using KorridorX.Models.Lookups;
using KorridorX.Models.Payments;
using KorridorX.Models.Providers;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Compliance;
using KorridorX.Services.Notifications;
using KorridorX.Services.PaymentChannels;
using KorridorX.Services.Payments;
using KorridorX.Services.Providers;
using KorridorX.Services.Wallets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KorridorX.Tests;

/// <summary>Real service workflow with an isolated in-memory store and a strict fake provider; no application host or external database.</summary>
public sealed class ConsumerUsdIdentificationWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_missing_identifier_exposes_action_required_without_starting_or_retrying_creation(bool failed)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        if (failed) await s.AddAccount("Failed", true);
        var type = await s.GetIdentification();
        Assert.Equal("Bank Verification Number", type!.Label);
        Assert.Equal("NG", type.CountryCode);
        foreach (var result in new[] { await s.Receiving.GetAsync(s.User.Id, s.Wallet.Id), await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id) })
        {
            Assert.Equal("ActionRequired", result.Status);
            Assert.False(result.CanRetry);
            Assert.Equal(type, result.Identification);
        }
        Assert.Equal(0, s.Api.Creates);
        Assert.Equal(0, s.Api.Updates);
        Assert.Equal(failed ? 1 : 0, await s.Db.WalletDepositAccounts.CountAsync());
        s.AssertNoIdentificationPersisted();
    }

    [Fact]
    public async Task Confirmed_present_identifier_skips_collection_and_does_not_expose_provider_value()
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create(); s.Api.Presence = BlaaizTinPresence.Present;
        Assert.Null(await s.GetIdentification());
        var result = await s.Receiving.GetAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("NotStarted", result.Status); Assert.Null(result.Identification);
        Assert.Equal(0, s.Api.Requirements); Assert.Equal(0, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }

    [Theory]
    [InlineData("presence")]
    [InlineData("type")]
    [InlineData("country")]
    [InlineData("id")]
    [InlineData("status")]
    [InlineData("outage")]
    [InlineData("null-data")]
    public async Task Unconfirmed_provider_outcomes_never_offer_a_form_or_retry_permission(string defect)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        switch (defect)
        {
            case "presence": s.Api.Presence = BlaaizTinPresence.Unknown; break;
            case "type": s.Api.Type = "business"; break;
            case "country": s.Api.Country = "US"; break;
            case "id": s.Api.ReturnedCustomerId = "another-individual"; break;
            case "status": s.Api.Status = "PENDING"; break;
            case "outage": s.Api.ReadError = new HttpRequestException("simulated outage"); break;
            case "null-data": s.Api.NullCustomerData = true; break;
        }
        var result = await s.Receiving.SetupAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal("ActionRequired", result.Status); Assert.False(result.CanRetry); Assert.Null(result.Identification);
        Assert.Equal(0, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
        Assert.Empty(await s.Db.WalletDepositAccounts.ToListAsync());
    }

    [Theory]
    [InlineData("foreign-user")]
    [InlineData("business-profile")]
    [InlineData("kyc-pending")]
    [InlineData("provider-pending")]
    [InlineData("ambiguous-provider")]
    [InlineData("disabled-channel")]
    [InlineData("frozen-wallet")]
    [InlineData("signa-review")]
    [InlineData("signa-association")]
    [InlineData("signa-other-customer")]
    public async Task Ownership_route_local_identity_and_current_Signa_checks_precede_provider_reads(string defect)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create(); var userId = s.User.Id;
        switch (defect)
        {
            case "foreign-user": userId = Guid.NewGuid(); break;
            case "business-profile": s.Profile.CustomerType = CustomerType.Business; break;
            case "kyc-pending": s.Profile.KycStatus = KycStatus.Pending; break;
            case "provider-pending": s.Mapping.ProviderStatus = "PENDING"; break;
            case "ambiguous-provider": s.Db.ProviderCustomers.Add(new ProviderCustomer { CustomerProfileId = s.Profile.Id, ProviderCustomerId = "other", ProviderStatus = "VERIFIED" }); break;
            case "disabled-channel": s.Channel.Status = PaymentChannelStatus.Paused; break;
            case "frozen-wallet": s.Wallet.Status = FinancialAccountStatus.Frozen; break;
            default:
                s.Db.SignaVerificationAttempts.Add(new SignaVerificationAttempt { CustomerProfileId = s.Profile.Id,
                    ProviderCustomerId = defect == "signa-other-customer" ? "other" : s.Mapping.ProviderCustomerId,
                    SessionStatus = defect == "signa-review" ? SignaVerificationSessionStatus.InReview : SignaVerificationSessionStatus.Approved,
                    AssociationStatus = defect == "signa-association" ? SignaCustomerAssociationStatus.Pending : SignaCustomerAssociationStatus.Linked });
                break;
        }
        await s.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Accounts.GetUsdConsumerIdentificationTypeAsync(userId, s.Wallet.Id, s.Channel.Id, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Accounts.SubmitUsdConsumerIdentificationAsync(userId, s.Wallet.Id, s.Channel.Id, ConsumerUsdIdentificationTestContext.Identifier, true, default));
        Assert.Equal(0, s.Api.Reads); Assert.Equal(0, s.Api.Requirements); Assert.Equal(0, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }

    [Theory]
    [InlineData("Pending", false, "Pending")]
    [InlineData("Pending", true, "Pending")]
    [InlineData("Creating", true, "Pending")]
    [InlineData("Active", false, "Ready")]
    [InlineData("Unknown", true, "ActionRequired")]
    [InlineData("Failed", false, "ActionRequired")]
    public async Task Existing_durable_outcomes_never_become_a_missing_identifier_form(string status, bool retry, string expected)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create(); await s.AddAccount(status, retry);
        Assert.Null(await s.GetIdentification());
        var result = await s.Receiving.GetAsync(s.User.Id, s.Wallet.Id);
        Assert.Equal(expected, result.Status); Assert.False(result.CanRetry); Assert.Null(result.Identification);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        Assert.Equal(0, s.Api.Reads); Assert.Equal(0, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }

    [Fact]
    public async Task Provider_pair_already_bound_to_a_business_wallet_is_not_imported_reassigned_or_recreated()
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        var businessWallet = new FinancialAccount { OwnerType = FinancialAccountOwnerType.Business, OwnerId = Guid.NewGuid(),
            AccountCode = "TEST-BUSINESS", AssetCode = "USD", AccountType = FinancialAccountType.Customer };
        s.Db.FinancialAccounts.Add(businessWallet);
        var existing = await s.AddAccount("Active", false, businessWallet.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetIdentification());
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Accounts.ProvisionAsync(s.User.Id, s.Wallet.Id, s.Channel.Id, false, default));
        Assert.Equal(businessWallet.Id, (await s.Db.WalletDepositAccounts.SingleAsync()).FinancialAccountId);
        Assert.Equal(existing.Id, (await s.Db.WalletDepositAccounts.SingleAsync()).Id);
        Assert.Equal(0, s.Api.Reads); Assert.Equal(0, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }

    [Fact]
    public async Task Explicit_consent_and_valid_BVN_update_only_the_saved_individual_then_confirm_live_presence()
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        await s.Submit();
        Assert.Equal(1, s.Api.Updates); Assert.Equal(3, s.Api.Reads);
        Assert.Equal(s.Mapping.ProviderCustomerId, s.Api.LastUpdatedCustomerId);
        Assert.Equal(ConsumerUsdIdentificationTestContext.Identifier, s.Api.LastValue);
        Assert.Equal(0, s.Api.Creates); Assert.Equal(0, s.Api.Lookups);
        Assert.Empty(await s.Db.WalletDepositAccounts.ToListAsync());
        Assert.Null(await s.GetIdentification());
        s.AssertNoIdentificationPersisted();
    }

    [Fact]
    public async Task Consent_is_required_before_provider_reads_or_identifier_submission()
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Accounts.SubmitUsdConsumerIdentificationAsync(s.User.Id, s.Wallet.Id, s.Channel.Id,
            ConsumerUsdIdentificationTestContext.Identifier, false, default));
        Assert.Equal(0, s.Api.Reads); Assert.Equal(0, s.Api.Requirements); Assert.Equal(0, s.Api.Updates);
    }

    [Theory]
    [InlineData("1112223334")]
    [InlineData("11122233344\n")]
    public async Task Invalid_value_never_reaches_provider_update(string value)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Accounts.SubmitUsdConsumerIdentificationAsync(s.User.Id, s.Wallet.Id, s.Channel.Id, value, true, default));
        Assert.DoesNotContain(value, error.Message); Assert.Equal(0, s.Api.Updates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Existing_identifier_at_initial_or_final_check_is_never_overwritten(bool finalCheck)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        s.Api.PresenceAtRead = n => !finalCheck || n > 1 ? BlaaizTinPresence.Present : BlaaizTinPresence.Missing;
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        Assert.Equal(0, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("mapping")]
    [InlineData("connection")]
    [InlineData("frozen-in-another-context")]
    public async Task Lifecycle_and_identity_are_rechecked_after_the_requirement_lookup_before_PUT(string change)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        s.Api.OnRequirement = () =>
        {
            if (change == "frozen-in-another-context")
            {
                using var other = new AppDbContext(s.MemoryOptions!);
                other.FinancialAccounts.Single(x => x.Id == s.Wallet.Id).Status = FinancialAccountStatus.Frozen;
                other.SaveChanges();
            }
            else if (change == "pending") s.Db.WalletDepositAccounts.Add(s.Account("Pending", false));
            else if (change == "mapping") s.Mapping.ProviderCustomerId = "changed-customer";
            else s.Resolver.ConnectionKey = new string('B', 64);
            s.Db.SaveChanges();
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        Assert.Equal(0, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }

    [Fact]
    public async Task Uncertain_submission_is_not_replayed_and_next_read_can_confirm_it_was_received()
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        s.Api.UpdateError = new TaskCanceledException("simulated timeout after submission");
        await Assert.ThrowsAsync<TaskCanceledException>(() => s.Submit());
        Assert.Equal(1, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
        Assert.Null(await s.GetIdentification());
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        Assert.Equal(1, s.Api.Updates);
        s.AssertNoIdentificationPersisted();
    }

    [Theory]
    [InlineData("still-missing")]
    [InlineData("unknown")]
    [InlineData("wrong-update-type")]
    [InlineData("wrong-update-country")]
    public async Task Update_success_requires_matching_identity_and_fresh_confirmed_presence(string defect)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        if (defect == "still-missing") s.Api.AfterUpdatePresence = BlaaizTinPresence.Missing;
        if (defect == "unknown") s.Api.AfterUpdatePresence = BlaaizTinPresence.Unknown;
        if (defect == "wrong-update-type") s.Api.UpdateType = "business";
        if (defect == "wrong-update-country") s.Api.UpdateCountry = "US";
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        Assert.Equal(1, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }

    [Theory]
    [InlineData(BlaaizTinPresence.Missing)]
    [InlineData(BlaaizTinPresence.Unknown)]
    public async Task Legacy_direct_provision_endpoint_cannot_bypass_identification_guard(BlaaizTinPresence presence)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create(); s.Api.Presence = presence;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Accounts.ProvisionAsync(s.User.Id, s.Wallet.Id, s.Channel.Id, false, default));
        Assert.Contains(presence == BlaaizTinPresence.Missing ? "identification step" : "identification status", error.Message);
        Assert.Equal(0, s.Api.Creates); Assert.Empty(await s.Db.WalletDepositAccounts.ToListAsync());
    }

    [Theory]
    [InlineData("country")]
    [InlineData("type")]
    [InlineData("label")]
    public async Task Identification_type_must_match_verified_individual_country(string defect)
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create();
        if (defect == "country") s.Api.RequirementCountry = "US";
        if (defect == "type") s.Api.RequirementType = "business";
        if (defect == "label") s.Api.Label = "";
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetIdentification());
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Submit());
        Assert.Equal(0, s.Api.Updates);
    }

    [Fact]
    public async Task Other_verified_country_uses_its_provider_label_and_validated_national_identifier()
    {
        await using var s = await ConsumerUsdIdentificationTestContext.Create(country: "GB");
        s.Api.Label = "National Insurance Number";
        Assert.Equal("National Insurance Number", (await s.GetIdentification())!.Label);
        await s.Accounts.SubmitUsdConsumerIdentificationAsync(s.User.Id, s.Wallet.Id, s.Channel.Id, "AB-12/34 CD", true, default);
        Assert.Equal("AB-12/34 CD", s.Api.LastValue); Assert.Equal(1, s.Api.Updates); Assert.Equal(0, s.Api.Creates);
    }
}

internal sealed class ConsumerUsdIdentificationTestContext : IAsyncDisposable
{
    internal const string Identifier = "11122233344";
    public required AppDbContext Db { get; init; }
    public required ApplicationUser User { get; init; }
    public required CustomerProfile Profile { get; init; }
    public required ProviderCustomer Mapping { get; init; }
    public required FinancialAccount Wallet { get; init; }
    public required ProviderWalletConfiguration ProviderWallet { get; init; }
    public required PaymentChannel Channel { get; init; }
    public required ConsumerUsdResolver Resolver { get; init; }
    public required ConsumerUsdProviderFake Api { get; init; }
    public required WalletDepositAccountService Accounts { get; init; }
    public required ConsumerWalletReceivingAccountService Receiving { get; init; }
    public DbContextOptions<AppDbContext>? MemoryOptions { get; init; }
    private bool OwnsDatabase { get; init; }

    public static async Task<ConsumerUsdIdentificationTestContext> Create(AppDbContext? db = null, string country = "NG")
    {
        var owns = db is null;
        var memoryOptions = owns ? new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("usd-identification-" + Guid.NewGuid()).Options : null;
        db ??= new AppDbContext(memoryOptions!);
        if (!await db.Assets.AnyAsync(x => x.Code == "USD")) db.Assets.Add(new Asset { Code = "USD", Name = "US Dollar", Symbol = "$",
            Type = AssetType.Fiat, IsSupported = true, IndividualEnabled = true, DepositEnabled = true });
        if (!await db.Countries.AnyAsync(x => x.Code == country)) db.Countries.Add(new Country { Code = country, Iso3Code = country == "NG" ? "NGA" : "GBR", IsSupported = true });
        if (!await db.CountryAssets.AnyAsync(x => x.CountryCode == country && x.AssetCode == "USD"))
            db.CountryAssets.Add(new CountryAsset { CountryCode = country, AssetCode = "USD", CanDeposit = true });
        var unique = Guid.NewGuid().ToString("N");
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "usd-id-" + unique, Email = unique + "@example.test", CountryCode = country };
        var profile = new CustomerProfile { User = user, CountryCode = country, FirstName = "Receiving", LastName = "Identity", KycStatus = KycStatus.Approved };
        var mapping = new ProviderCustomer { CustomerProfile = profile, ProviderCustomerId = "customer-" + unique, ProviderStatus = "VERIFIED" };
        var wallet = new FinancialAccount { OwnerType = FinancialAccountOwnerType.User, OwnerId = user.Id, AccountCode = "USD-ID-" + unique,
            AssetCode = "USD", AccountType = FinancialAccountType.Customer, Status = FinancialAccountStatus.Active };
        var resolver = new ConsumerUsdResolver { WalletId = "wallet-" + unique };
        var providerWallet = new ProviderWalletConfiguration { ProviderCode = "BLAAIZ", Environment = resolver.EnvironmentName,
            ProviderWalletId = resolver.WalletId, AssetCode = "USD", NetworkCode = "", DisplayName = "USD identity test",
            IsActive = true, CollectionEnabled = true, DefaultForCollection = true, VerifiedAt = DateTime.UtcNow, VerifiedConnectionKey = resolver.ConnectionKey };
        var channel = new PaymentChannel { ProviderWalletConfigurationId = providerWallet.Id, Environment = resolver.EnvironmentName,
            ProviderCode = "BLAAIZ", CountryCode = country, AssetCode = "USD", Direction = PaymentChannelDirection.Deposit,
            CapabilityCode = BlaaizChannelCapabilities.VirtualAccount, DisplayName = "USD identity test", IndividualEnabled = true,
            ProviderCapabilityConfirmed = true, HasBeenActivated = true, Status = PaymentChannelStatus.Active };
        db.CustomerProfiles.Add(profile); db.ProviderCustomers.Add(mapping); db.KycProfiles.Add(new KycProfile { CustomerProfile = profile, Status = KycStatus.Approved });
        db.FinancialAccounts.Add(wallet); db.ProviderWalletConfigurations.Add(providerWallet); db.PaymentChannels.Add(channel);
        await db.SaveChangesAsync();
        var client = DispatchProxy.Create<IBlaaizApiClient, ConsumerUsdProviderFake>(); var api = (ConsumerUsdProviderFake)(object)client;
        api.CustomerId = mapping.ProviderCustomerId; api.Country = country; api.RequirementCountry = country;
        var contexts = new WalletFundingContextService(db, null!, new ComplianceGateService(db));
        var channels = new PaymentChannelService(db, resolver, Options.Create(new BlaaizOptions { IsEnabled = true, BaseUrl = "https://api-prod.blaaiz.com" }), new CollectionPaymentMethodPolicy());
        var notifications = new NotificationQueueService(db, Options.Create(new NotificationDeliveryOptions { Firebase = new FirebasePushDeliveryOptions { IsEnabled = true } }));
        var accounts = new WalletDepositAccountService(db, channels, contexts, resolver, client, null!, null!, notifications);
        return new() { Db = db, User = user, Profile = profile, Mapping = mapping, Wallet = wallet, ProviderWallet = providerWallet, Channel = channel,
            Resolver = resolver, Api = api, Accounts = accounts, Receiving = new(db, contexts, channels, accounts, resolver, NullLogger<ConsumerWalletReceivingAccountService>.Instance),
            MemoryOptions = memoryOptions, OwnsDatabase = owns };
    }

    public Task<KorridorX.Dtos.Wallets.ConsumerWalletIdentificationDto?> GetIdentification() =>
        Accounts.GetUsdConsumerIdentificationTypeAsync(User.Id, Wallet.Id, Channel.Id, default);
    public Task Submit() => Accounts.SubmitUsdConsumerIdentificationAsync(User.Id, Wallet.Id, Channel.Id, Identifier, true, default);
    public WalletDepositAccount Account(string status, bool retry, Guid? walletId = null) => new()
    {
        FinancialAccountId = walletId ?? Wallet.Id, PaymentChannelId = Channel.Id, ProviderWalletConfigurationId = ProviderWallet.Id,
        ProviderWalletId = ProviderWallet.ProviderWalletId, ProviderCustomerId = Mapping.ProviderCustomerId,
        Environment = Resolver.EnvironmentName, ConnectionKey = Resolver.ConnectionKey, AssetCode = "USD", Status = status, CanRetryCreation = retry,
        AccountNumber = "12345678", AccountName = "Receiving Identity", BankName = "Test bank", RoutingNumber = "123456789"
    };
    public async Task<WalletDepositAccount> AddAccount(string status, bool retry, Guid? walletId = null)
    { var row = Account(status, retry, walletId); Db.WalletDepositAccounts.Add(row); await Db.SaveChangesAsync(); return row; }
    public void AssertNoIdentificationPersisted()
    {
        Db.ChangeTracker.DetectChanges();
        Assert.All(Db.ChangeTracker.Entries(), entry =>
        {
            Assert.Equal(EntityState.Unchanged, entry.State);
            foreach (var value in entry.Properties.Select(x => x.CurrentValue).OfType<string>()) Assert.DoesNotContain(Identifier, value);
        });
        Assert.Empty(Db.AuditLogs); Assert.Empty(Db.LedgerPostings); Assert.Empty(Db.Collections);
        Assert.Equal(0m, Wallet.AvailableBalance); Assert.Equal(0m, Wallet.SettledBalance);
    }
    public ValueTask DisposeAsync() => OwnsDatabase ? Db.DisposeAsync() : ValueTask.CompletedTask;
}

internal sealed class ConsumerUsdResolver : IProviderWalletResolver
{
    public string EnvironmentName { get; } = "UsdIdentification-" + Guid.NewGuid().ToString("N");
    public string ConnectionKey { get; set; } = new('A', 64);
    public string WalletId { get; set; } = "";
    public Task<string> SelectAsync(string operationType, Guid operationId, string providerCode, string assetCode, string? networkCode,
        string purpose, bool previouslySubmitted, CancellationToken ct = default) => Task.FromResult(WalletId);
}

public class ConsumerUsdProviderFake : DispatchProxy
{
    public string CustomerId { get; set; } = "";
    public string? ReturnedCustomerId { get; set; }
    public string Type { get; set; } = "individual";
    public string Status { get; set; } = "VERIFIED";
    public string Country { get; set; } = "NG";
    public string RequirementCountry { get; set; } = "NG";
    public string RequirementType { get; set; } = "individual";
    public string Label { get; set; } = "Bank Verification Number";
    public BlaaizTinPresence Presence { get; set; } = BlaaizTinPresence.Missing;
    public BlaaizTinPresence AfterUpdatePresence { get; set; } = BlaaizTinPresence.Present;
    public Func<int, BlaaizTinPresence>? PresenceAtRead { get; set; }
    public Action? OnRequirement { get; set; }
    public Exception? ReadError { get; set; }
    public Exception? UpdateError { get; set; }
    public Exception? CreateError { get; set; }
    public string UpdateType { get; set; } = "individual";
    public string? UpdateCountry { get; set; }
    public bool NullCustomerData { get; set; }
    public bool Ready { get; set; }
    public bool LookupFound { get; set; } = true;
    public int Reads { get; private set; }
    public int Requirements { get; private set; }
    public int Updates { get; private set; }
    public int Creates { get; private set; }
    public int Lookups { get; private set; }
    public string? LastValue { get; private set; }
    public string? LastUpdatedCustomerId { get; private set; }
    private string? LastWalletId { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(IBlaaizApiClient.GetCustomerAsync):
                Reads++;
                if (ReadError is not null) return Task.FromException<BlaaizApiResult<BlaaizCustomerEnvelope>>(ReadError);
                return CustomerResult(NullCustomerData ? null! : new BlaaizCustomerData { Id = ReturnedCustomerId ?? CustomerId, Type = Type,
                    Country = Country, VerificationStatus = Status, TinPresence = PresenceAtRead?.Invoke(Reads) ?? Presence });
            case nameof(IBlaaizApiClient.GetIndividualIdentificationTypeAsync):
                Requirements++; OnRequirement?.Invoke();
                return Task.FromResult(new BlaaizApiResult<BlaaizIdentificationTypeEnvelope>(new() { Data = new() {
                    Label = Label, Country = RequirementCountry, CustomerType = RequirementType } }, "{}", Guid.NewGuid()));
            case nameof(IBlaaizApiClient.UpdateIndividualCustomerTinAsync):
                Updates++; LastUpdatedCustomerId = (string)args![0]!; LastValue = (string)args[1]!; Presence = AfterUpdatePresence;
                if (UpdateError is not null) return Task.FromException<BlaaizApiResult<BlaaizCustomerEnvelope>>(UpdateError);
                return CustomerResult(new() { Id = CustomerId, Type = UpdateType, Country = UpdateCountry ?? Country, VerificationStatus = Status, TinPresence = Presence });
            case nameof(IBlaaizApiClient.CreateVirtualBankAccountAsync):
                Creates++; LastWalletId = ((BlaaizVirtualBankAccountRequest)args![0]!).WalletId;
                if (CreateError is not null) return Task.FromException<BlaaizApiResult<BlaaizVirtualBankAccountEnvelope>>(CreateError);
                return AccountResult();
            case nameof(IBlaaizApiClient.GetVirtualBankAccountsAsync):
                Lookups++; LastWalletId = (string)args![0]!;
                return LookupFound ? AccountResult() : Task.FromResult(new BlaaizApiResult<BlaaizVirtualBankAccountEnvelope>(new(), "{\"data\":[]}", Guid.NewGuid()));
            default: throw new InvalidOperationException("Unexpected provider operation in USD identification test.");
        }
    }
    private static Task<BlaaizApiResult<BlaaizCustomerEnvelope>> CustomerResult(BlaaizCustomerData value) =>
        Task.FromResult(new BlaaizApiResult<BlaaizCustomerEnvelope>(new() { Data = value }, "{\"data\":{\"tin\":\"***REDACTED***\"}}", Guid.NewGuid()));
    private Task<BlaaizApiResult<BlaaizVirtualBankAccountEnvelope>> AccountResult()
    {
        var raw = JsonSerializer.Serialize(new { data = new { id = "account-" + CustomerId, customer_id = CustomerId, wallet_id = LastWalletId,
            currency = "USD", status = Ready ? "SUCCESSFUL" : "PENDING", account_number = Ready ? "12345678" : null,
            account_name = Ready ? "Receiving Identity" : null, bank_name = Ready ? "Test bank" : null, routing_number = Ready ? "123456789" : null } });
        return Task.FromResult(new BlaaizApiResult<BlaaizVirtualBankAccountEnvelope>(new(), raw, Guid.NewGuid()));
    }
}
