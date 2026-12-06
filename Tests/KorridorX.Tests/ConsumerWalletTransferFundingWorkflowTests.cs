using KorridorX.Dtos.Marketplace;
using KorridorX.Models.Fx;
using KorridorX.Providers.Fx;
using KorridorX.Services.FinancialCore;
using KorridorX.Services.Marketplace;
using KorridorX.Services.Treasury;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Reflection;
using KorridorX.Configuration;
using KorridorX.Providers.Remittance;
using KorridorX.Services.BusinessFunding;
using KorridorX.Services.Compliance;
using KorridorX.Services.Notifications;
using KorridorX.Services.PaymentChannels;
using KorridorX.Services.Providers;
using KorridorX.Services.References;
using KorridorX.Services.Security;
using KorridorX.Services.Transfers;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Net.Http.Json;
using KorridorX.Data;
using KorridorX.Dtos.Auth;
using KorridorX.Dtos.Fx;
using KorridorX.Dtos.Payments;
using KorridorX.Dtos.Recipients;
using KorridorX.Dtos.Support;
using KorridorX.Services.Support;
using KorridorX.Dtos.Transfers;
using KorridorX.Dtos.Wallets;
using KorridorX.Infrastructure;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Payments;
using KorridorX.Models.Providers;
using KorridorX.Services.Payments;
using KorridorX.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KorridorX.Tests;

[Collection(ReleaseCandidateDatabaseCollection.Name)]
public sealed class ConsumerWalletTransferFundingWorkflowTests
{
    private readonly ReleaseCandidateDatabaseFixture _fixture;

    public ConsumerWalletTransferFundingWorkflowTests(ReleaseCandidateDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [DatabaseIntegrationFact]
    public async Task Full_wallet_balance_funds_transfer_without_external_collection()
    {
        using var client = _fixture.CreateClient();
        var setup = await CreateTransferAsync(client, 500m);

        Assert.Equal(TransferStatus.PaymentReceived, setup.Transfer.Status);

        var fundingResponse = await client.GetAsync($"/api/transfers/{setup.Transfer.Id}/funding");
        Assert.Equal(HttpStatusCode.OK, fundingResponse.StatusCode);
        var fundingEnvelope = await fundingResponse.ReadApiResponseAsync<ConsumerTransferFundingDto>();
        var funding = Assert.IsType<ConsumerTransferFundingDto>(fundingEnvelope.Data);

        Assert.True(funding.IsFullyFunded);
        Assert.Equal(0m, funding.ExternalFundingRequired);
        Assert.Equal(setup.Transfer.TotalPayableAmount, funding.ReservedAmount);
        Assert.Equal(setup.WalletId, funding.FinancialAccountId);

        var methodsResponse = await client.GetAsync($"/api/transfers/{setup.Transfer.Id}/collection-methods");
        Assert.Equal(HttpStatusCode.BadRequest, methodsResponse.StatusCode);
    }

    [DatabaseIntegrationFact]
    public async Task Partial_wallet_balance_collects_only_deficit_then_credits_and_reserves_once()
    {
        using var client = _fixture.CreateClient();
        var setup = await CreateTransferAsync(client, 40m);

        Assert.Equal(TransferStatus.PendingPayment, setup.Transfer.Status);

        var fundingBeforeResponse = await client.GetAsync($"/api/transfers/{setup.Transfer.Id}/funding");
        Assert.Equal(HttpStatusCode.OK, fundingBeforeResponse.StatusCode);
        var fundingBeforeEnvelope = await fundingBeforeResponse.ReadApiResponseAsync<ConsumerTransferFundingDto>();
        var fundingBefore = Assert.IsType<ConsumerTransferFundingDto>(fundingBeforeEnvelope.Data);

        Assert.Equal(40m, fundingBefore.ReservedAmount);
        Assert.Equal(setup.Transfer.TotalPayableAmount - 40m, fundingBefore.ExternalFundingRequired);
        Assert.False(fundingBefore.IsFullyFunded);

        var collectionResponse = await client.PostJsonAsync(
            $"/api/transfers/{setup.Transfer.Id}/collections",
            new CreateCollectionRequestDto(PaymentMethod.Card));

        Assert.Equal(HttpStatusCode.OK, collectionResponse.StatusCode);
        var collectionEnvelope = await collectionResponse.ReadApiResponseAsync<CollectionDetailsDto>();
        var collectionDetails = Assert.IsType<CollectionDetailsDto>(collectionEnvelope.Data);

        Assert.Equal(fundingBefore.ExternalFundingRequired, collectionDetails.Collection.Amount);
        Assert.Equal(setup.WalletId, collectionDetails.Collection.FinancialAccountId);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var statuses = scope.ServiceProvider.GetRequiredService<ICollectionStatusService>();

            var collection = await db.Collections
                .Include(x => x.Transfer)
                .SingleAsync(x => x.Id == collectionDetails.Collection.Id);

            // This workflow simulates funding without an external provider receipt.
            // Provider-backed completion now requires an immutable confirmed transaction.
            collection.ProviderCode = "Test";

            var initiated = await statuses.ApplyTransitionAsync(
                collection,
                CollectionStatus.Initiated,
                new CollectionStatusTransitionContext(
                    Source: "WalletFundingTest",
                    Reason: "Synthetic local collection initiation."));
            Assert.True(initiated);

            var changed = await statuses.ApplyTransitionAsync(
                collection,
                CollectionStatus.Successful,
                new CollectionStatusTransitionContext(
                    Source: "WalletFundingTest",
                    Reason: "Synthetic local collection success."));
            Assert.True(changed);

            await db.SaveChangesAsync();

            var replayChanged = await statuses.ApplyTransitionAsync(
                collection,
                CollectionStatus.Successful,
                new CollectionStatusTransitionContext(
                    Source: "WalletFundingTest",
                    Reason: "Synthetic duplicate collection success."));
            Assert.False(replayChanged);

            await db.SaveChangesAsync();

            db.ChangeTracker.Clear();

            var wallet = await db.FinancialAccounts
                .AsNoTracking()
                .SingleAsync(x => x.Id == setup.WalletId);
            var reservation = await db.FinancialReservations
                .AsNoTracking()
                .SingleAsync(x =>
                    x.Type == FinancialReservationType.Transfer &&
                    x.RelatedEntityType == nameof(KorridorX.Models.Transfers.Transfer) &&
                    x.RelatedEntityId == setup.Transfer.Id &&
                    !x.IsDeleted);
            var transfer = await db.Transfers
                .AsNoTracking()
                .SingleAsync(x => x.Id == setup.Transfer.Id);

            Assert.Equal(TransferStatus.PaymentReceived, transfer.Status);
            Assert.Equal(setup.Transfer.TotalPayableAmount, reservation.Amount);
            Assert.Equal(FinancialReservationStatus.Active, reservation.Status);
            Assert.Equal(setup.Transfer.TotalPayableAmount, wallet.HeldBalance);
            Assert.Equal(setup.Transfer.TotalPayableAmount, wallet.SettledBalance);
            Assert.Equal(0m, wallet.AvailableBalance);

            Assert.Equal(
                1,
                await db.LedgerTransactions.CountAsync(x =>
                    x.Type == LedgerTransactionType.ExternalCollectionCredit &&
                    x.RelatedEntityType == nameof(Collection) &&
                    x.RelatedEntityId == collection.Id &&
                    !x.IsDeleted));
        }

        var fundingAfterResponse = await client.GetAsync($"/api/transfers/{setup.Transfer.Id}/funding");
        Assert.Equal(HttpStatusCode.OK, fundingAfterResponse.StatusCode);
        var fundingAfterEnvelope = await fundingAfterResponse.ReadApiResponseAsync<ConsumerTransferFundingDto>();
        var fundingAfter = Assert.IsType<ConsumerTransferFundingDto>(fundingAfterEnvelope.Data);

        Assert.True(fundingAfter.IsFullyFunded);
        Assert.Equal(0m, fundingAfter.ExternalFundingRequired);
        Assert.Equal(setup.Transfer.TotalPayableAmount, fundingAfter.ReservedAmount);
    }

    [DatabaseIntegrationFact]
    public async Task Cancelling_partially_wallet_funded_transfer_releases_held_balance()
    {
        using var client = _fixture.CreateClient();
        var setup = await CreateTransferAsync(client, 30m);

        Assert.Equal(TransferStatus.PendingPayment, setup.Transfer.Status);

        var cancelResponse = await client.PostJsonAsync(
            $"/api/transfers/{setup.Transfer.Id}/cancel",
            new CancelTransferRequestDto("Cancel partial wallet funding test"));

        await cancelResponse.EnsureSuccessWithBodyAsync();
        Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);

        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var wallet = await db.FinancialAccounts
            .AsNoTracking()
            .SingleAsync(x => x.Id == setup.WalletId);
        var reservation = await db.FinancialReservations
            .AsNoTracking()
            .SingleAsync(x =>
                x.Type == FinancialReservationType.Transfer &&
                x.RelatedEntityType == nameof(KorridorX.Models.Transfers.Transfer) &&
                x.RelatedEntityId == setup.Transfer.Id &&
                !x.IsDeleted);

        Assert.Equal(30m, wallet.AvailableBalance);
        Assert.Equal(0m, wallet.HeldBalance);
        Assert.Equal(FinancialReservationStatus.Released, reservation.Status);
        Assert.Equal(30m, reservation.ReleasedAmount);
    }

[DatabaseIntegrationFact]
public async Task Cancelling_fully_funded_not_dispatched_transfer_restores_wallet_once()
{
    using var client = _fixture.CreateClient();
    var setup = await CreateTransferAsync(client, 500m);
    Assert.Equal(TransferStatus.PaymentReceived, setup.Transfer.Status);

    using var cancel = await client.PostJsonAsync(
        $"/api/transfers/{setup.Transfer.Id}/cancel",
        new CancelTransferRequestDto("Cancel before processing"));
    await cancel.EnsureSuccessWithBodyAsync();
    var cancelled = await cancel.ReadApiResponseAsync<TransferDetailsDto>();
    Assert.Equal(TransferStatus.Cancelled, Assert.IsType<TransferDetailsDto>(cancelled.Data).Transfer.Status);

    // A repeated cancellation must not release the wallet reservation twice.
    using var repeated = await client.PostJsonAsync(
        $"/api/transfers/{setup.Transfer.Id}/cancel",
        new CancelTransferRequestDto("Repeated cancellation"));
    Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);

    await using var scope = _fixture.Factory.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var wallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == setup.WalletId);
    var reservation = await db.FinancialReservations.AsNoTracking().SingleAsync(x =>
        x.Type == FinancialReservationType.Transfer &&
        x.RelatedEntityType == nameof(KorridorX.Models.Transfers.Transfer) &&
        x.RelatedEntityId == setup.Transfer.Id && !x.IsDeleted);
    Assert.Equal(500m, wallet.SettledBalance);
    Assert.Equal(500m, wallet.AvailableBalance);
    Assert.Equal(0m, wallet.HeldBalance);
    Assert.Equal(FinancialReservationStatus.Released, reservation.Status);
    Assert.Equal(setup.Transfer.TotalPayableAmount, reservation.ReleasedAmount);
    Assert.Equal(0m, reservation.CapturedAmount);
    Assert.Equal(0, await db.Payouts.CountAsync(x => x.TransferId == setup.Transfer.Id));
    Assert.Equal(1, await db.LedgerTransactions.CountAsync(x =>
        x.Type == LedgerTransactionType.ReservationRelease &&
        x.RelatedEntityType == nameof(KorridorX.Models.Transfers.Transfer) &&
        x.RelatedEntityId == setup.Transfer.Id));
}

[DatabaseIntegrationFact]
public async Task Cancellation_is_blocked_once_payout_record_exists_and_hold_is_preserved()
{
    using var client = _fixture.CreateClient();
    var setup = await CreateTransferAsync(client, 500m);
    Assert.Equal(TransferStatus.PaymentReceived, setup.Transfer.Status);
    await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Payouts.Add(new Payout
        {
            TransferId = setup.Transfer.Id,
            Reference = $"KXPO-TEST-{Guid.NewGuid():N}",
            CurrencyCode = setup.Transfer.DestinationCurrencyCode,
            Amount = setup.Transfer.DestinationAmount,
            PaymentMethod = PaymentMethod.BankTransfer,
            Status = PayoutStatus.Pending,
            ProviderCode = "Blaaiz"
        });
        await db.SaveChangesAsync();
    }

    using var response = await client.PostJsonAsync(
        $"/api/transfers/{setup.Transfer.Id}/cancel",
        new CancelTransferRequestDto("Attempt late cancellation"));
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

    await using var verify = _fixture.Factory.Services.CreateAsyncScope();
    var view = verify.ServiceProvider.GetRequiredService<AppDbContext>();
    var transfer = await view.Transfers.AsNoTracking().SingleAsync(x => x.Id == setup.Transfer.Id);
    var wallet = await view.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == setup.WalletId);
    var reservation = await view.FinancialReservations.AsNoTracking().SingleAsync(x =>
        x.Type == FinancialReservationType.Transfer &&
        x.RelatedEntityType == nameof(KorridorX.Models.Transfers.Transfer) &&
        x.RelatedEntityId == setup.Transfer.Id && !x.IsDeleted);
    Assert.Equal(TransferStatus.PaymentReceived, transfer.Status);
    Assert.Equal(setup.Transfer.TotalPayableAmount, wallet.HeldBalance);
    Assert.Equal(500m - setup.Transfer.TotalPayableAmount, wallet.AvailableBalance);
    Assert.Equal(FinancialReservationStatus.Active, reservation.Status);
    Assert.Equal(0m, reservation.ReleasedAmount);
}

    [DatabaseIntegrationFact]
    public async Task Managed_unavailable_NGN_route_is_rejected_before_wallet_reservation()
    {
        using var client = _fixture.CreateClient();
        var setup = await PrepareTransferAsync(client, 500m);
        var channelId = Guid.NewGuid();
        var walletConfigurationId = Guid.NewGuid();
        try
        {
            await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var resolver = scope.ServiceProvider.GetRequiredService<IProviderWalletResolver>();
                db.ProviderWalletConfigurations.Add(new ProviderWalletConfiguration {
                    Id = walletConfigurationId, ProviderCode = "BLAAIZ", Environment = resolver.EnvironmentName,
                    AssetCode = "NGN", NetworkCode = "", DisplayName = "NGN preflight fixture",
                    ProviderWalletId = "preflight-" + Guid.NewGuid().ToString("N"), IsActive = true,
                    PayoutEnabled = true, VerifiedAt = DateTime.UtcNow, VerifiedConnectionKey = resolver.ConnectionKey });
                db.PaymentChannels.Add(new PaymentChannel {
                    Id = channelId, ProviderCode = "BLAAIZ", Environment = resolver.EnvironmentName,
                    ProviderWalletConfigurationId = walletConfigurationId, AssetCode = "NGN", CountryCode = "NG",
                    Direction = PaymentChannelDirection.Withdrawal, CapabilityCode = "bank-payout",
                    DisplayName = "Paused NGN preflight fixture", IndividualEnabled = true,
                    HasBeenActivated = true, Status = PaymentChannelStatus.Paused,
                    ProviderCapabilityConfirmed = true });
                await db.SaveChangesAsync();
            }
            var response = await client.PostJsonAsync("/api/transfers", setup.Request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("KX-PAYOUT-005", await response.Content.ReadAsStringAsync());
            await using var checkScope = _fixture.Factory.Services.CreateAsyncScope();
            var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var wallet = await checkDb.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == setup.WalletId);
            Assert.Equal(500m, wallet.AvailableBalance);
            Assert.Equal(0m, wallet.HeldBalance);
            Assert.False(await checkDb.Transfers.AnyAsync(x => x.TransferQuoteId == setup.QuoteId));
            Assert.False(await checkDb.FinancialReservations.AnyAsync(x => x.FinancialAccountId == setup.WalletId));
            Assert.False((await checkDb.TransferQuotes.AsNoTracking().SingleAsync(x => x.Id == setup.QuoteId)).IsUsed);
        }
        finally
        {
            await using var cleanupScope = _fixture.Factory.Services.CreateAsyncScope();
            var cleanup = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await cleanup.PaymentChannels.Where(x => x.Id == channelId).ExecuteDeleteAsync();
            await cleanup.ProviderWalletConfigurations.Where(x => x.Id == walletConfigurationId).ExecuteDeleteAsync();
        }
    }

    [DatabaseIntegrationFact]
    public async Task Reporting_a_transfer_links_its_details_and_reuses_the_open_case_without_moving_funds()
    {
        using var client = _fixture.CreateClient();
        var setup = await CreateTransferAsync(client, 500m);
        var request = new ReportTransferRequestDto { Description = "My transfer has not progressed." };
        using var first = await client.PostJsonAsync(
            $"/api/support/transfers/{setup.Transfer.Id}/reports", request);
        await first.EnsureSuccessWithBodyAsync();
        var ticket = Assert.IsType<SupportTicketDetailsDto>(
            (await first.ReadApiResponseAsync<SupportTicketDetailsDto>()).Data);
        Assert.Equal(setup.Transfer.Id, ticket.Ticket.TransferId);
        Assert.Contains(setup.Transfer.Reference, ticket.Summary);
        Assert.Contains("Status: PaymentReceived", ticket.Summary);
        Assert.Contains("Recipient amount:", ticket.Summary);
        Assert.Contains("Fee:", ticket.Summary);

        using var repeated = await client.PostJsonAsync(
            $"/api/support/transfers/{setup.Transfer.Id}/reports", request);
        await repeated.EnsureSuccessWithBodyAsync();
        var same = Assert.IsType<SupportTicketDetailsDto>(
            (await repeated.ReadApiResponseAsync<SupportTicketDetailsDto>()).Data);
        Assert.Equal(ticket.Ticket.Id, same.Ticket.Id);
        Assert.Single(same.Messages);
        using var receipt = await client.GetAsync($"/api/transfers/{setup.Transfer.Id}/receipt");
        Assert.Equal(HttpStatusCode.BadRequest, receipt.StatusCode);
        using var dispute = await client.PostJsonAsync(
            $"/api/support/transfers/{setup.Transfer.Id}/disputes",
            new CreateTransferDisputeRequestDto {
                DisputeType = TransferDisputeType.TransferNotReceived, Reason = "Not received"
            });
        Assert.Equal(HttpStatusCode.BadRequest, dispute.StatusCode);

        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var support = scope.ServiceProvider.GetRequiredService<ISupportService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            support.ReportTransferAsync(Guid.NewGuid(), setup.Transfer.Id, request));
        var wallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == setup.WalletId);
        var transfer = await db.Transfers.AsNoTracking().SingleAsync(x => x.Id == setup.Transfer.Id);
        Assert.Equal(TransferStatus.PaymentReceived, transfer.Status);
        Assert.False(transfer.IsOperationalHold);
        Assert.Equal(500m, wallet.SettledBalance);
        Assert.Equal(setup.Transfer.TotalPayableAmount, wallet.HeldBalance);
        Assert.Equal(500m - setup.Transfer.TotalPayableAmount, wallet.AvailableBalance);
        Assert.Equal(0, await db.Payouts.CountAsync(x => x.TransferId == setup.Transfer.Id));
        Assert.Equal(1, await db.SupportTickets.CountAsync(x => x.TransferId == setup.Transfer.Id));
        Assert.Equal(0, await db.TransferDisputes.CountAsync(x => x.TransferId == setup.Transfer.Id));

        using var cancelled = await client.PostJsonAsync(
            $"/api/transfers/{setup.Transfer.Id}/cancel", new CancelTransferRequestDto("Cancel fixture"));
        await cancelled.EnsureSuccessWithBodyAsync();
        using var afterCancel = await client.PostJsonAsync(
            $"/api/support/transfers/{setup.Transfer.Id}/reports", request);
        Assert.Equal(HttpStatusCode.BadRequest, afterCancel.StatusCode);
        using var cancelledReceipt = await client.GetAsync(
            $"/api/transfers/{setup.Transfer.Id}/receipt");
        Assert.Equal(HttpStatusCode.BadRequest, cancelledReceipt.StatusCode);
    }

    private async Task<TransferSetup> CreateTransferAsync(HttpClient client, decimal walletBalance,
        string sourceCurrency = "USD", string sourceCountry = "US", decimal sourceAmount = 100m)
    {
        var setup = await PrepareTransferAsync(client, walletBalance, sourceCurrency, sourceCountry, sourceAmount);
        var transferResponse = await client.PostJsonAsync("/api/transfers", setup.Request);
        await transferResponse.EnsureSuccessWithBodyAsync();
        Assert.Equal(HttpStatusCode.OK, transferResponse.StatusCode);
        var transferEnvelope = await transferResponse.ReadApiResponseAsync<TransferDetailsDto>();
        var details = Assert.IsType<TransferDetailsDto>(transferEnvelope.Data);
        return new TransferSetup(setup.UserId, setup.WalletId, details.Transfer);
    }

    private async Task<PreparedTransfer> PrepareTransferAsync(HttpClient client, decimal walletBalance,
        string sourceCurrency = "USD", string sourceCountry = "US", decimal sourceAmount = 100m)
    {
        var email = $"wallet-transfer-{Guid.NewGuid():N}@example.test";
        var (registration, authentication) = await client.RegisterConfirmAndLoginAsync(
            _fixture.Factory.Services,
            new RegisterRequestDto(
                "Wallet",
                "Tester",
                email,
                "ReleaseCandidate!123",
                "+12145550101",
                sourceCountry,
                UserType.Consumer));
        client.UseBearerToken(authentication.AccessToken);

        var pinResponse = await client.PutAsJsonAsync(
            "/api/auth/transaction-pin",
            new SetTransactionPinRequestDto("ReleaseCandidate!123", "2468"));
        Assert.Equal(HttpStatusCode.OK, pinResponse.StatusCode);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = await db.CustomerProfiles.SingleAsync(x => x.UserId == registration.UserId);
            profile.KycStatus = KycStatus.Approved;
            profile.KycApprovedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var walletResponse = await client.PostJsonAsync(
            "/api/wallets",
            new CreateConsumerWalletRequestDto(sourceCurrency));
        Assert.Equal(HttpStatusCode.OK, walletResponse.StatusCode);
        var walletEnvelope = await walletResponse.ReadApiResponseAsync<ConsumerWalletDto>();
        var walletDto = Assert.IsType<ConsumerWalletDto>(walletEnvelope.Data);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var wallet = await db.FinancialAccounts.SingleAsync(x => x.Id == walletDto.Id);
            wallet.SettledBalance = walletBalance;
            wallet.AvailableBalance = walletBalance;
            wallet.HeldBalance = 0m;
            await db.SaveChangesAsync();
        }

        var recipientResponse = await client.PostJsonAsync(
            "/api/recipients",
            new CreateRecipientRequestDto(
                "Ada",
                "Recipient",
                null,
                "Ada",
                "NG",
                "+2348012345678",
                "ada.recipient@example.test",
                "Family"));
        Assert.Equal(HttpStatusCode.OK, recipientResponse.StatusCode);
        var recipientEnvelope = await recipientResponse.ReadApiResponseAsync<RecipientDto>();
        var recipient = Assert.IsType<RecipientDto>(recipientEnvelope.Data);

        var bankResponse = await client.PostJsonAsync(
            $"/api/recipients/{recipient.Id}/bank-accounts",
            new AddRecipientBankAccountRequestDto(
                "NG",
                "NGN",
                "KorridorX Test Bank",
                "999",
                null,
                "Ada Recipient",
                "0123456789",
                null,
                null,
                null,
                null,
                true));
        Assert.Equal(HttpStatusCode.OK, bankResponse.StatusCode);
        var bankEnvelope = await bankResponse.ReadApiResponseAsync<RecipientBankAccountDto>();
        var bankAccount = Assert.IsType<RecipientBankAccountDto>(bankEnvelope.Data);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.PayoutDestinationProviderMappings.Add(new PayoutDestinationProviderMapping
            {
                DestinationType = PayoutDestinationType.RecipientBankAccount,
                DestinationId = bankAccount.Id,
                ProviderCode = ProviderCode.Blaaiz,
                ProviderBankId = "999",
                ProviderPartyId = $"test-party-{Guid.NewGuid():N}",
                ProviderDestinationId = $"test-destination-{Guid.NewGuid():N}",
                IsVerified = true,
                VerificationAttemptedAt = DateTime.UtcNow,
                VerifiedAt = DateTime.UtcNow,
                ProviderVerifiedAccountName = bankAccount.AccountName,
                ProviderVerificationReference = $"test-verification-{Guid.NewGuid():N}",
                IsActive = true
            });
            await db.SaveChangesAsync();
        }

        var quoteResponse = await client.PostJsonAsync(
            "/api/transfer-quotes",
            new CreateTransferQuoteRequestDto
            {
                SourceCountryCode = sourceCountry,
                DestinationCountryCode = "NG",
                SourceCurrencyCode = sourceCurrency,
                DestinationCurrencyCode = "NGN",
                TransferType = TransferType.ConsumerToConsumer,
                SourceAmount = sourceAmount
            });
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quoteEnvelope = await quoteResponse.ReadApiResponseAsync<TransferQuoteDto>();
        var quote = Assert.IsType<TransferQuoteDto>(quoteEnvelope.Data);

        return new PreparedTransfer(registration.UserId, walletDto.Id, quote.Id,
            new CreateTransferRequestDto(quote.Id, recipient.Id, bankAccount.Id, null,
                TransferPurpose.FamilySupport, "Consumer wallet funding integration test", "2468"));
    }


    [DatabaseIntegrationFact]
    public async Task CAD_customer_reservation_settles_once_through_the_NGN_provider_wallet()
    {
        using var client = _fixture.CreateClient();
        var setup = await CreateTransferAsync(client, 500m, "CAD", "CA", 5m);
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var options = Options.Create(new BlaaizOptions { IsEnabled = true,
            BaseUrl = "https://blaaiz.example.test", ClientId = "destination-wallet-fixture" });
        var environment = new DestinationEnvironment("Destination-" + Guid.NewGuid().ToString("N"));
        var resolver = new ProviderWalletResolver(db, options, environment);
        var wallet = new ProviderWalletConfiguration { ProviderCode = "BLAAIZ", Environment = environment.EnvironmentName,
            ProviderWalletId = "ngn-settlement-" + Guid.NewGuid().ToString("N"), AssetCode = "NGN", NetworkCode = "",
            DisplayName = "NGN settlement fixture", IsActive = true, PayoutEnabled = true,
            VerifiedAt = DateTime.UtcNow, VerifiedConnectionKey = resolver.ConnectionKey };
        db.ProviderWalletConfigurations.Add(wallet);
        await db.SaveChangesAsync();
        var channels = new PaymentChannelService(db, resolver, options, new CollectionPaymentMethodPolicy());
        await channels.SaveAsync(null, Guid.NewGuid(), new(null, wallet.Id, "NGN", "NG",
            PaymentChannelDirection.Withdrawal, "bank-payout", "NGN settlement", "", true, false, true,
            PaymentChannelStatus.Active, 10, 0m, null, "Destination-wallet regression fixture."), default);
        var remittance = DispatchProxy.Create<IRemittanceProvider, DestinationProviderProxy>();
        var provider = (DestinationProviderProxy)(object)remittance;
        var liquidity = new DestinationLiquidity();
        var service = new PayoutService(db,
            scope.ServiceProvider.GetRequiredService<IReferenceGenerator>(),
            scope.ServiceProvider.GetRequiredService<IPayoutStatusService>(),
            remittance, new DestinationCompliance(),
            scope.ServiceProvider.GetRequiredService<ITransferStatusService>(),
            scope.ServiceProvider.GetRequiredService<IBusinessFundingService>(),
            scope.ServiceProvider.GetRequiredService<ITransferRiskService>(),
            scope.ServiceProvider.GetRequiredService<IComplianceScreeningService>(),
            scope.ServiceProvider.GetRequiredService<IOutboundFundsRestrictionService>(),
            resolver, channels, liquidity,
            scope.ServiceProvider.GetRequiredService<IComplianceDailyLimitService>());
        await service.DispatchForTransferAsync(setup.Transfer.Id, "DestinationWalletFixture", setup.UserId);
        await service.DispatchForTransferAsync(setup.Transfer.Id, "DestinationWalletFixture", setup.UserId);

        Assert.Equal(1, provider.Calls);
        var sent = Assert.IsType<RemittancePayoutRequest>(provider.Request);
        Assert.Equal("NGN", sent.SourceCurrencyCode);
        Assert.Equal("NGN", sent.DestinationCurrencyCode);
        Assert.Equal(wallet.ProviderWalletId, sent.WalletId);
        Assert.Equal(setup.Transfer.DestinationAmount, sent.DestinationAmount);
        Assert.Null(sent.FromAmount);
        Assert.Equal("NGN", liquidity.Currency);
        Assert.Equal(wallet.ProviderWalletId, liquidity.WalletId);
        db.ChangeTracker.Clear();
        var customerWallet = await db.FinancialAccounts.SingleAsync(x => x.Id == setup.WalletId);
        var reservation = await db.FinancialReservations.SingleAsync(x =>
            x.RelatedEntityType == "Transfer" && x.RelatedEntityId == setup.Transfer.Id && !x.IsDeleted);
        var transfer = await db.Transfers.SingleAsync(x => x.Id == setup.Transfer.Id);
        Assert.Equal("CAD", customerWallet.AssetCode);
        Assert.Equal(500m - setup.Transfer.TotalPayableAmount, customerWallet.SettledBalance);
        Assert.Equal(customerWallet.SettledBalance, customerWallet.AvailableBalance);
        Assert.Equal(0m, customerWallet.HeldBalance);
        Assert.Equal(setup.Transfer.TotalPayableAmount, reservation.CapturedAmount);
        Assert.Equal(FinancialReservationStatus.Captured, reservation.Status);
        Assert.Equal("CAD", transfer.SourceCurrencyCode);
        Assert.Equal(setup.Transfer.CustomerRate, transfer.CustomerRate);
        Assert.Equal(TransferStatus.Completed, transfer.Status);
        Assert.Equal(wallet.Id, (await db.ProviderWalletSelections.SingleAsync(x =>
            x.OperationType == "Payout" && x.OperationId == sent.PayoutId)).WalletConfigurationId);
        Assert.Equal(1, await db.PayoutAttempts.CountAsync(x => x.PayoutId == sent.PayoutId));
        var receipt = Assert.Single(await db.NotificationMessages.AsNoTracking().Where(x =>
            x.UserId == setup.UserId && x.Channel == NotificationChannels.Email &&
            x.RelatedEntityType == "Transfer" && x.RelatedEntityId == setup.Transfer.Id.ToString() &&
            x.Subject.StartsWith(TransferCompletionNotificationStager.CompletedSubject)).ToListAsync());
        Assert.Contains(setup.Transfer.Reference, receipt.Subject);
        Assert.Equal(NotificationStatuses.Pending, receipt.Status);
        scope.ServiceProvider.GetRequiredService<TransferCompletionNotificationStager>().Stage(transfer);
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.NotificationMessages.CountAsync(x => x.UserId == setup.UserId &&
            x.RelatedEntityId == setup.Transfer.Id.ToString() &&
            x.Subject.StartsWith(TransferCompletionNotificationStager.CompletedSubject)));

        using var receiptResponse = await client.GetAsync(
            $"/api/transfers/{setup.Transfer.Id}/receipt");
        await receiptResponse.EnsureSuccessWithBodyAsync();
        Assert.True(receiptResponse.Headers.CacheControl?.NoStore);
        var document = Assert.IsType<TransferReceiptDto>(
            (await receiptResponse.ReadApiResponseAsync<TransferReceiptDto>()).Data);
        Assert.Equal(setup.Transfer.Id, document.TransferId);
        Assert.Equal(setup.Transfer.Reference, document.Reference);
        Assert.Equal("Completed", document.Status);
        Assert.Equal("5.00", document.SourceAmount);
        Assert.Equal("CAD", document.SourceCurrencyCode);
        Assert.Equal("NGN", document.DestinationCurrencyCode);
        Assert.NotNull(document.CompletedAt);
        Assert.DoesNotContain("0123456789", document.MaskedDestination ?? "");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<TransferReceiptService>()
                .GetAsync(Guid.NewGuid(), setup.Transfer.Id));
        using var reportCompleted = await client.PostJsonAsync(
            $"/api/support/transfers/{setup.Transfer.Id}/reports",
            new ReportTransferRequestDto { Description = "Should use Dispute." });
        Assert.Equal(HttpStatusCode.BadRequest, reportCompleted.StatusCode);

        var disputeRequest = new CreateTransferDisputeRequestDto {
            DisputeType = TransferDisputeType.TransferNotReceived,
            Reason = "Please investigate delivery with the recipient."
        };
        using var opened = await client.PostJsonAsync(
            $"/api/support/transfers/{setup.Transfer.Id}/disputes", disputeRequest);
        await opened.EnsureSuccessWithBodyAsync();
        var dispute = Assert.IsType<TransferDisputeDto>(
            (await opened.ReadApiResponseAsync<TransferDisputeDto>()).Data);
        using var replayed = await client.PostJsonAsync(
            $"/api/support/transfers/{setup.Transfer.Id}/disputes", disputeRequest);
        await replayed.EnsureSuccessWithBodyAsync();
        var sameDispute = Assert.IsType<TransferDisputeDto>(
            (await replayed.ReadApiResponseAsync<TransferDisputeDto>()).Data);
        Assert.Equal(dispute.Id, sameDispute.Id);
        using var caseResponse = await client.GetAsync($"/api/support/tickets/{dispute.SupportTicketId}");
        await caseResponse.EnsureSuccessWithBodyAsync();
        var caseDetails = Assert.IsType<SupportTicketDetailsDto>(
            (await caseResponse.ReadApiResponseAsync<SupportTicketDetailsDto>()).Data);
        Assert.Contains(caseDetails.Messages, x =>
            x.Body.Contains("Status: Completed") && x.Body.Contains(setup.Transfer.Reference));
        db.ChangeTracker.Clear();
        var unchangedTransfer = await db.Transfers.AsNoTracking().SingleAsync(x => x.Id == setup.Transfer.Id);
        var unchangedWallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == setup.WalletId);
        Assert.Equal(TransferStatus.Completed, unchangedTransfer.Status);
        Assert.False(unchangedTransfer.IsOperationalHold);
        Assert.Equal(customerWallet.SettledBalance, unchangedWallet.SettledBalance);
        Assert.Equal(0m, unchangedWallet.HeldBalance);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(1, await db.TransferDisputes.CountAsync(x => x.TransferId == setup.Transfer.Id));
    }

    [DatabaseIntegrationFact]
    public async Task Automatic_house_routing_dispatches_once_and_posts_principal_with_safe_normal_fallback()
    {
        // This test runs alone in a fresh disposable database. Only provider boundaries
        // are simulated; the dispatcher, matching, reservation and ledger services are real.
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var reservations = services.GetRequiredService<IFinancialReservationService>();
        var operations = services.GetRequiredService<IMarketplaceOperationsService>();
        var pair = await operations.CreatePairAsync(new CreateMarketplacePairRequestDto(
            "CAD", "NGN", 1m, 1000000m, 1m, 0.01m, MarketplacePairStatus.Active), null);
        using var buyerClient = _fixture.CreateClient();
        var (buyer, _) = await buyerClient.RegisterConfirmAndLoginAsync(_fixture.Factory.Services,
            new RegisterRequestDto("Market", "Buyer", $"route-buyer-{Guid.NewGuid():N}@example.test",
                "ReleaseCandidate!123", "+12145550101", "CA", UserType.Consumer));
        var buyerProfile = await db.CustomerProfiles.SingleAsync(x => x.UserId == buyer.UserId);
        buyerProfile.KycStatus = KycStatus.Approved;
        buyerProfile.KycApprovedAt = DateTime.UtcNow;
        FinancialAccount BuyerWallet(string asset, decimal balance) => new()
        {
            OwnerType = FinancialAccountOwnerType.User, OwnerId = buyer.UserId,
            AccountCode = $"ROUTE-{asset}-{Guid.NewGuid():N}", AssetCode = asset,
            AccountType = FinancialAccountType.Customer, Status = FinancialAccountStatus.Active,
            SettledBalance = balance, AvailableBalance = balance
        };
        var buyerBase = BuyerWallet("CAD", 0m);
        var buyerQuote = BuyerWallet("NGN", 20000m);
        var houseSource = HouseAccountProvisioningRules.CreateZeroBalanceAccount("CAD", buyer.UserId);
        var houseDestination = HouseAccountProvisioningRules.CreateZeroBalanceAccount("NGN", buyer.UserId);
        houseSource.SettledBalance = houseSource.AvailableBalance = 30m;
        db.FinancialAccounts.AddRange(buyerBase, buyerQuote, houseSource, houseDestination);
        var rate = new RoutingRateDouble { Rate = 1100m };
        db.FxProviderRateConfigurations.Add(new FxProviderRateConfiguration
        {
            MarketplacePairId = pair.Id, SourceCurrencyCode = "CAD", DestinationCurrencyCode = "NGN",
            ProviderCode = "Blaaiz", ProviderRateId = "routing-test-rate", IsActive = true,
            ActivatedConnectionKey = rate.ConnectionKey, ScheduleMode = "Disabled"
        });
        await db.SaveChangesAsync();
        var bid = await services.GetRequiredService<IMarketplaceOrderService>().CreateOrderAsync(buyer.UserId,
            new CreateTradeOrderRequestDto(pair.Id, TradeOrderSide.Buy, TradeOrderType.Limit,
                10m, 1400m, TradeOrderTimeInForce.GoodTillCancelled));
        db.ChangeTracker.Clear();
        var options = Options.Create(new BlaaizOptions { IsEnabled = true,
            BaseUrl = "https://blaaiz.example.test", ClientId = "route-dispatch-fixture" });
        var environment = new DestinationEnvironment("RouteDispatchTest");
        var resolver = new ProviderWalletResolver(db, options, environment);
        var wallet = new ProviderWalletConfiguration { ProviderCode = "BLAAIZ", Environment = environment.EnvironmentName,
            ProviderWalletId = "route-test-wallet", AssetCode = "NGN", NetworkCode = "", DisplayName = "Route fixture",
            IsActive = true, PayoutEnabled = true, VerifiedAt = DateTime.UtcNow, VerifiedConnectionKey = resolver.ConnectionKey };
        db.ProviderWalletConfigurations.Add(wallet);
        await db.SaveChangesAsync();
        var channels = new PaymentChannelService(db, resolver, options, new CollectionPaymentMethodPolicy());
        await channels.SaveAsync(null, Guid.NewGuid(), new(null, wallet.Id, "NGN", "NG",
            PaymentChannelDirection.Withdrawal, "bank-payout", "Route fixture", "", true, false, true,
            PaymentChannelStatus.Active, 10, 0m, null, "Isolated routing test."), default);
        var liquidity = new RoutingLiquidityDouble(wallet.ProviderWalletId);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HouseSendRouting:Enabled"] = "true", ["MarketplaceMaintenance:Enabled"] = "true",
            ["HouseSendRouting:Environment"] = environment.EnvironmentName,
            ["HouseSendRouting:SourceCurrency"] = "CAD", ["HouseSendRouting:DestinationCurrency"] = "NGN",
            ["HouseSendRouting:MaximumSourceAmount"] = "10", ["HouseSendRouting:EstimatedAdditionalCost"] = "50",
            ["HouseSendRouting:MinimumBenefit"] = "100", ["HouseSendRouting:PayoutFeeAllowance"] = "25"
        }).Build();
        var router = new HouseSendDispatchRouter(new RoutingTestScopes(
            services.GetRequiredService<IServiceScopeFactory>(), rate, liquidity), config);
        var remittance = DispatchProxy.Create<IRemittanceProvider, DestinationProviderProxy>();
        var provider = (DestinationProviderProxy)(object)remittance;
        var dispatcher = new PayoutService(db, services.GetRequiredService<IReferenceGenerator>(),
            services.GetRequiredService<IPayoutStatusService>(), remittance, new DestinationCompliance(),
            services.GetRequiredService<ITransferStatusService>(), services.GetRequiredService<IBusinessFundingService>(),
            services.GetRequiredService<ITransferRiskService>(), services.GetRequiredService<IComplianceScreeningService>(),
            services.GetRequiredService<IOutboundFundsRestrictionService>(), resolver, channels, liquidity,
            services.GetRequiredService<IComplianceDailyLimitService>(), houseRouting: router, houseReservations: reservations);

        async Task<TransferSetup> FundAsync()
        {
            using var client = _fixture.CreateClient();
            var setup = await CreateTransferAsync(client, 500m, "CAD", "CA", 5m);
            Assert.Equal(TransferStatus.PaymentReceived, setup.Transfer.Status);
            Assert.Equal(5m, setup.Transfer.SourceAmount);
            Assert.Equal(5375m, setup.Transfer.DestinationAmount);
            db.ChangeTracker.Clear();
            return setup;
        }
        async Task CheckCompletedAsync(TransferSetup setup, int expectedCalls)
        {
            await dispatcher.DispatchForTransferAsync(setup.Transfer.Id, "System", setup.UserId);
            await dispatcher.DispatchForTransferAsync(setup.Transfer.Id, "System", setup.UserId);
            Assert.Equal(expectedCalls, provider.Calls);
            var request = Assert.IsType<RemittancePayoutRequest>(provider.Request);
            Assert.Equal(setup.Transfer.DestinationAmount, request.DestinationAmount);
            Assert.Equal(wallet.ProviderWalletId, request.WalletId);
            Assert.Equal("NGN", request.SourceCurrencyCode);
            Assert.Equal("NGN", request.DestinationCurrencyCode);
            db.ChangeTracker.Clear();
            var transfer = await db.Transfers.AsNoTracking().SingleAsync(x => x.Id == setup.Transfer.Id);
            Assert.Equal(TransferStatus.Completed, transfer.Status);
            Assert.False(transfer.IsOperationalHold);
            Assert.Equal(setup.Transfer.CustomerRate, transfer.CustomerRate);
            Assert.Equal(setup.Transfer.DestinationAmount, transfer.DestinationAmount);
            Assert.Equal(setup.Transfer.TotalPayableAmount, transfer.TotalPayableAmount);
            var payout = await db.Payouts.AsNoTracking().SingleAsync(x => x.TransferId == transfer.Id);
            Assert.Equal(PayoutStatus.Successful, payout.Status);
            Assert.Equal(request.PayoutId, payout.Id);
            Assert.Equal(1, await db.PayoutAttempts.CountAsync(x => x.PayoutId == payout.Id));
            var customerHold = await db.FinancialReservations.AsNoTracking().SingleAsync(x =>
                x.RelatedEntityType == "Transfer" && x.RelatedEntityId == transfer.Id && !x.IsDeleted);
            Assert.Equal(FinancialReservationStatus.Captured, customerHold.Status);
            Assert.Equal(setup.Transfer.TotalPayableAmount, customerHold.CapturedAmount);
            var customerWallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == setup.WalletId);
            Assert.Equal(500m - setup.Transfer.TotalPayableAmount, customerWallet.SettledBalance);
            Assert.Equal(customerWallet.SettledBalance, customerWallet.AvailableBalance);
            Assert.Equal(0m, customerWallet.HeldBalance);
        }
        var routed = await FundAsync();
        await CheckCompletedAsync(routed, 1);
        var routedId = HouseSendOrderStagingService.OrderIdForTransfer(routed.Transfer.Id);
        var routedOrder = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == routedId);
        Assert.Equal(TradeOrderStatus.Filled, routedOrder.Status);
        Assert.Equal(5m, routedOrder.FilledQuantity);
        var recovery = await HouseSendOrderRecoveryService.InspectAsync(db, routed.Transfer.Id);
        Assert.Equal("FullySettled", recovery.Outcome);
        Assert.Equal(7000m, recovery.SettledQuote);
        Assert.Equal(1, rate.Calls);
        Assert.Contains(5400m, liquidity.RequiredAmounts);
        var routedPayoutId = await db.Payouts.Where(x => x.TransferId == routed.Transfer.Id).Select(x => x.Id).SingleAsync();
        var houseHold = await db.FinancialReservations.AsNoTracking().SingleAsync(x =>
            x.RelatedEntityType == "HouseSendPayoutAccounting" && x.RelatedEntityId == routedPayoutId);
        Assert.Equal(7000m, houseHold.Amount);
        Assert.Equal(routed.Transfer.DestinationAmount, houseHold.CapturedAmount);
        Assert.Equal(1625m, houseHold.RemainingAmount);
        Assert.Equal(0m, houseHold.ReleasedAmount);
        Assert.Single(await db.LedgerTransactions.AsNoTracking().Where(x =>
            x.IdempotencyScope == "HouseSendPrincipalReplenishment:v1" &&
            x.IdempotencyKey == routed.Transfer.Id.ToString("N") && x.Amount == 5m && x.ReversedAt == null).ToListAsync());
        var sourceAfter = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == houseSource.Id);
        var destinationAfter = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == houseDestination.Id);
        Assert.Equal(30m, sourceAfter.AvailableBalance); Assert.Equal(30m, sourceAfter.SettledBalance);
        Assert.Equal(0m, sourceAfter.HeldBalance);
        Assert.Equal(1625m, destinationAfter.HeldBalance); Assert.Equal(0m, destinationAfter.AvailableBalance);
        Assert.Equal(1625m, destinationAfter.SettledBalance);
        Assert.Equal(5m, (await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == bid.Id)).RemainingQuantity);
        Assert.Equal(5m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyerBase.Id)).AvailableBalance);

        // An explicit switch-off must preserve ordinary Send and not consume remaining liquidity.
        config["HouseSendRouting:Enabled"] = "false";
        var disabled = await FundAsync();
        await CheckCompletedAsync(disabled, 2);
        Assert.Equal(1, rate.Calls);
        Assert.False(await db.TradeOrders.IgnoreQueryFilters().AnyAsync(x => x.Id == HouseSendOrderStagingService.OrderIdForTransfer(disabled.Transfer.Id)));
        // Saved prices still look favourable, but a better current provider benchmark rejects the trade.
        config["HouseSendRouting:Enabled"] = "true";
        rate.Rate = 1600m;
        var unfavourable = await FundAsync();
        await CheckCompletedAsync(unfavourable, 3);
        Assert.Equal(2, rate.Calls);
        Assert.False(await db.TradeOrders.IgnoreQueryFilters().AnyAsync(x => x.Id == HouseSendOrderStagingService.OrderIdForTransfer(unfavourable.Transfer.Id)));
        Assert.Equal(5m, (await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == bid.Id)).RemainingQuantity);
        Assert.Equal(30m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == houseSource.Id)).AvailableBalance);
        Assert.Equal(1625m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == houseDestination.Id)).HeldBalance);
        Assert.Single(await db.LedgerTransactions.AsNoTracking().Where(x => x.IdempotencyScope == "HouseSendPrincipalReplenishment:v1").ToListAsync());
    }

    private sealed class RoutingRateDouble : IFxRateProvider
    {
        public string ProviderCode => "Blaaiz";
        public string ConnectionKey => "routing-test-connection";
        public bool IsAvailable => true;
        public decimal Rate { get; set; }
        public int Calls { get; private set; }
        public Task<FxProviderRate> GetRateAsync(string sourceCurrencyCode, string destinationCurrencyCode,
            string? providerRateId = null, CancellationToken ct = default)
        {
            Calls++;
            Assert.Equal("CAD", sourceCurrencyCode); Assert.Equal("NGN", destinationCurrencyCode);
            Assert.Equal("routing-test-rate", providerRateId);
            var now = DateTime.UtcNow;
            return Task.FromResult(new FxProviderRate(sourceCurrencyCode, destinationCurrencyCode, Rate,
                providerRateId!, now, now, now, ConnectionKey, Guid.NewGuid(), true, false));
        }
    }

    private sealed class RoutingLiquidityDouble(string expectedWallet) : IProviderPayoutLiquidityService
    {
        public List<decimal> RequiredAmounts { get; } = new();
        public Task EnsureAvailableAsync(string providerCode, string currencyCode, decimal requiredAmount,
            string? preferredProviderWalletId = null, CancellationToken ct = default)
        {
            Assert.Equal("Blaaiz", providerCode); Assert.Equal("NGN", currencyCode);
            Assert.Equal(expectedWallet, preferredProviderWalletId);
            Assert.InRange(requiredAmount, 1m, 20000m);
            RequiredAmounts.Add(requiredAmount);
            return Task.CompletedTask;
        }
    }

    // Each router invocation uses a real fresh application scope for financial services.
    // Only the coordinator's two external-provider dependencies are replaced.
    private sealed class RoutingTestScopes(IServiceScopeFactory inner, IFxRateProvider rate,
        IProviderPayoutLiquidityService liquidity) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new RoutingTestScope(inner.CreateScope(), rate, liquidity);
    }
    private sealed class RoutingTestScope(IServiceScope inner, IFxRateProvider rate,
        IProviderPayoutLiquidityService liquidity) : IServiceScope, IServiceProvider, IAsyncDisposable
    {
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type serviceType)
        {
            var services = inner.ServiceProvider;
            if (serviceType != typeof(HouseSendRoutingCoordinator))
                throw new NotSupportedException("Unexpected routing fixture service.");
            var db = services.GetRequiredService<AppDbContext>();
            return new HouseSendRoutingCoordinator(db,
                new HouseSendExecutionAssessmentService(db, new[] { rate }, liquidity),
                services.GetRequiredService<IFinancialReservationService>(),
                services.GetRequiredService<IMarketplaceMatchingEngine>(),
                services.GetRequiredService<IMarketplaceOrderService>(),
                NullLogger<HouseSendRoutingCoordinator>.Instance);
        }
        public void Dispose() => inner.Dispose();
        public async ValueTask DisposeAsync()
        {
            if (inner is IAsyncDisposable disposable) await disposable.DisposeAsync();
            else inner.Dispose();
        }
    }

    public class DestinationProviderProxy : DispatchProxy
    {
        public RemittancePayoutRequest? Request { get; private set; }
        public int Calls { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_ProviderName") return "Blaaiz";
            if (method?.Name == "get_ProviderCode") return ProviderCode.Blaaiz;
            if (method?.Name == nameof(IRemittanceProvider.InitiatePayoutAsync))
            {
                Calls++;
                Request = (RemittancePayoutRequest)args![0]!;
                return Task.FromResult(new RemittancePayoutResult("settled-" + Guid.NewGuid().ToString("N"),
                    "fixture-reference", "SUCCESSFUL", Request.DestinationCurrencyCode, Request.DestinationAmount,
                    null, null, DateTime.UtcNow, "{}", Guid.NewGuid()));
            }
            throw new NotSupportedException("No external provider operations are allowed in this fixture.");
        }
    }
    private sealed class DestinationCompliance : IComplianceGateService
    {
        public Task<ComplianceGateResult> EnsureCanInitiateMoneyMovementAsync(Guid a, ProviderCode b,
            CancellationToken ct = default) => Task.FromResult(new ComplianceGateResult("fixture-customer", "VERIFIED"));
        public Task<ComplianceGateResult> EnsureBusinessCanInitiateMoneyMovementAsync(Guid a, ProviderCode b,
            CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class DestinationLiquidity : IProviderPayoutLiquidityService
    {
        public string? Currency { get; private set; }
        public string? WalletId { get; private set; }
        public Task EnsureAvailableAsync(string provider, string currency, decimal amount,
            string? walletId = null, CancellationToken ct = default)
        { Currency = currency; WalletId = walletId; return Task.CompletedTask; }
    }
    private sealed class DestinationEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "KorridorX.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record PreparedTransfer(Guid UserId, Guid WalletId, Guid QuoteId, CreateTransferRequestDto Request);

    private sealed record TransferSetup(
        Guid UserId,
        Guid WalletId,
        TransferDto Transfer);
}
