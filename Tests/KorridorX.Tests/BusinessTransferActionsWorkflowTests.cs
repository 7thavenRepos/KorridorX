using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using KorridorX.Data;
using KorridorX.Dtos.Auth;
using KorridorX.Dtos.BusinessTransfers;
using KorridorX.Dtos.Support;
using KorridorX.Dtos.Transfers;
using KorridorX.Models.BusinessBeneficiaries;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Fx;
using KorridorX.Models.Payments;
using KorridorX.Models.Transfers;
using KorridorX.Services.BusinessContext;
using KorridorX.Services.BusinessTransfers;
using KorridorX.Services.Compliance;
using KorridorX.Services.EmbeddedFinance;
using KorridorX.Services.FinancialCore;
using KorridorX.Services.Payments;
using KorridorX.Services.Transfers;
using KorridorX.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace KorridorX.Tests;

// Requires the existing explicitly configured disposable PostgreSQL fixture.
// Never include this class in the local pure-test filter.
[Collection(ReleaseCandidateDatabaseCollection.Name)]
public sealed class BusinessTransferActionsWorkflowTests(ReleaseCandidateDatabaseFixture fixture)
{
    [DatabaseIntegrationFact]
    public async Task Funded_cancel_releases_principal_and_fee_once_and_preserves_settled_balance()
    {
        using var client = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(client);
        Assert.True((await DetailsAsync(client, scenario.TransferId)).CanCancel);

        using var response = await client.PostJsonAsync(
            CancelUrl(scenario), new CancelTransferRequestDto("  Duplicate business payment.  "));
        await response.EnsureSuccessWithBodyAsync();
        var details = (await response.ReadApiResponseAsync<BusinessTransferDetailsDto>()).Data!;
        Assert.Equal(TransferStatus.Cancelled, details.Transfer.Status);
        Assert.False(details.CanCancel);
        Assert.Single(details.Timeline, x => x.EventType == "TRANSFER_CANCELLED");

        using var retry = await client.PostJsonAsync(CancelUrl(scenario), new CancelTransferRequestDto(null));
        await retry.EnsureSuccessWithBodyAsync();
        await AssertWalletAsync(scenario, 20000m, 0m, 1);
        await using var db = Database();
        var reservation = await db.FinancialReservations.SingleAsync(x => x.Id == scenario.ReservationId);
        Assert.Equal(FinancialReservationStatus.Released, reservation.Status);
        Assert.Equal(15101.50m, reservation.ReleasedAmount);
        Assert.Equal(0m, reservation.CapturedAmount);
        Assert.Equal("Duplicate business payment.", reservation.ReleaseReason);
        Assert.Equal(1, await db.TransferStatusHistories.CountAsync(x =>
            x.TransferId == scenario.TransferId && x.NewStatus == TransferStatus.Cancelled));
        var release = await db.LedgerTransactions.Include(x => x.Postings).SingleAsync(x =>
            x.RelatedEntityId == scenario.TransferId && x.Type == LedgerTransactionType.ReservationRelease);
        Assert.Equal(15101.50m, release.Amount);
        Assert.Equal(2, release.Postings.Count);
        Assert.Contains(release.Postings, x => x.BalanceBucket == LedgerBalanceBucket.Held &&
            x.Side == LedgerPostingSide.Debit && x.Amount == 15101.50m);
        Assert.Contains(release.Postings, x => x.BalanceBucket == LedgerBalanceBucket.Available &&
            x.Side == LedgerPostingSide.Credit && x.Amount == 15101.50m);
    }

    [DatabaseIntegrationFact]
    public async Task Unfunded_pending_approval_and_payment_can_be_cancelled_without_money_entries()
    {
        foreach (var status in new[] { TransferStatus.PendingApproval, TransferStatus.PendingPayment })
        foreach (var source in new[] { BusinessFundingSource.BusinessWallet, BusinessFundingSource.ExternalCollection })
        {
            using var client = fixture.CreateClient();
            var scenario = await CreateScenarioAsync(client, status, source, reserved: false);
            Assert.True((await DetailsAsync(client, scenario.TransferId)).CanCancel);
            using var response = await client.PostJsonAsync(CancelUrl(scenario), new CancelTransferRequestDto(""));
            await response.EnsureSuccessWithBodyAsync();
            Assert.Equal(TransferStatus.Cancelled, (await DetailsAsync(client, scenario.TransferId)).Transfer.Status);
            await AssertWalletAsync(scenario, 20000m, 0m, 0);
        }
    }

    [DatabaseIntegrationFact]
    public async Task Both_view_and_create_permissions_are_required_before_cancellation()
    {
        using var owner = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(owner);
        foreach (var permissions in new[] { BusinessPermission.ViewTransfers, BusinessPermission.CreateTransfers })
        {
            using var member = fixture.CreateClient();
            var memberId = await LoginAsync(member);
            await using (var db = Database())
            {
                db.BusinessUsers.Add(new BusinessUser {
                    BusinessProfileId = scenario.BusinessId, UserId = memberId,
                    Role = BusinessUserRole.Member, Permissions = permissions, IsActive = true
                });
                await db.SaveChangesAsync();
            }
            SelectBusiness(member, scenario.BusinessId);
            using var denied = await member.PostJsonAsync(CancelUrl(scenario), new CancelTransferRequestDto("Cancel."));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            if (permissions == BusinessPermission.ViewTransfers)
                Assert.False((await DetailsAsync(member, scenario.TransferId)).CanCancel);
            else
            {
                using var receipt = await member.GetAsync($"/api/business/transfers/{scenario.TransferId}/receipt");
                Assert.Equal(HttpStatusCode.Forbidden, receipt.StatusCode);
            }
            await AssertWalletAsync(scenario, 4898.50m, 15101.50m, 0);
        }
        using var tooLong = await owner.PostJsonAsync(
            CancelUrl(scenario), new CancelTransferRequestDto(new string('x', 1001)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        await AssertWalletAsync(scenario, 4898.50m, 15101.50m, 0);
    }

    [DatabaseIntegrationFact]
    public async Task Selected_business_ownership_is_enforced_for_receipt_cancel_and_report()
    {
        using var owner = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(owner);
        Guid otherBusiness;
        await using (var db = Database())
        {
            var business = new BusinessProfile {
                OwnerUserId = scenario.UserId, BusinessName = "Other selected business", CountryCode = "NG"
            };
            db.BusinessProfiles.Add(business);
            await db.SaveChangesAsync();
            otherBusiness = business.Id;
        }
        SelectBusiness(owner, otherBusiness);
        using var receipt = await owner.GetAsync($"/api/business/transfers/{scenario.TransferId}/receipt");
        using var cancel = await owner.PostJsonAsync(CancelUrl(scenario), new CancelTransferRequestDto("Wrong business."));
        using var report = await owner.PostJsonAsync(ReportUrl(scenario), new ReportTransferRequestDto { Description = "Wrong business." });
        Assert.Equal(HttpStatusCode.BadRequest, receipt.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, cancel.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, report.StatusCode);
        await AssertWalletAsync(scenario, 4898.50m, 15101.50m, 0);
        await using var check = Database();
        Assert.False(await check.SupportTickets.AnyAsync(x => x.TransferId == scenario.TransferId));
    }

    [DatabaseIntegrationFact]
    public async Task Completed_business_receipt_is_masked_no_store_and_read_only()
    {
        using var client = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(client, TransferStatus.Completed, reserved: false);
        using var response = await client.GetAsync($"/api/business/transfers/{scenario.TransferId}/receipt");
        await response.EnsureSuccessWithBodyAsync();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var receipt = (await response.ReadApiResponseAsync<TransferReceiptDto>()).Data!;
        Assert.Equal("15101.50", receipt.TotalPayableAmount);
        Assert.Equal("101.50", receipt.FeeAmount);
        Assert.Equal("****6789", receipt.MaskedDestination);
        Assert.Equal("Business actions test", receipt.SenderName);
        Assert.Equal("Business recipient", receipt.RecipientName);
        Assert.DoesNotContain("0123456789", await response.Content.ReadAsStringAsync());
        foreach (var status in new[] { TransferStatus.PaymentReceived, TransferStatus.RefundPending, TransferStatus.Cancelled })
        {
            await using (var db = Database())
            {
                await db.Transfers.Where(x => x.Id == scenario.TransferId)
                    .ExecuteUpdateAsync(x => x.SetProperty(t => t.Status, status));
            }
            using var unavailable = await client.GetAsync($"/api/business/transfers/{scenario.TransferId}/receipt");
            Assert.Equal(HttpStatusCode.BadRequest, unavailable.StatusCode);
        }
        await AssertWalletAsync(scenario, 20000m, 0m, 0);
    }

    [DatabaseIntegrationFact]
    public async Task Dispatch_spent_funds_and_external_receipts_block_both_details_and_post()
    {
        foreach (var issue in new[] { "payout", "provider-id", "provider-reference", "payout-time",
            "captured", "partial", "refund-pending", "external-received", "stale-collection" })
        {
            using var client = fixture.CreateClient();
            var scenario = await CreateScenarioAsync(client);
            await using (var db = Database())
            {
                var transfer = await db.Transfers.SingleAsync(x => x.Id == scenario.TransferId);
                var reservation = await db.FinancialReservations.SingleAsync(x => x.Id == scenario.ReservationId);
                switch (issue)
                {
                    case "payout":
                        db.Payouts.Add(new Payout { TransferId = transfer.Id, Reference = Reference("PAY"),
                            CurrencyCode = "NGN", Amount = 15000m, PaymentMethod = PaymentMethod.BankTransfer });
                        break;
                    case "provider-id": transfer.ProviderTransferId = "already-submitted"; break;
                    case "provider-reference": transfer.ProviderReference = "already-submitted"; break;
                    case "payout-time": transfer.PayoutInitiatedAt = DateTime.UtcNow; break;
                    case "captured": reservation.Status = FinancialReservationStatus.Captured; reservation.CapturedAmount = reservation.Amount; break;
                    case "partial": reservation.CapturedAmount = 1m; break;
                    case "refund-pending": transfer.Status = TransferStatus.RefundPending; break;
                    case "external-received": transfer.BusinessFundingSource = BusinessFundingSource.ExternalCollection; break;
                    case "stale-collection":
                        transfer.Status = TransferStatus.PendingPayment;
                        db.Collections.Add(new Collection { TransferId = transfer.Id, Reference = Reference("COL"),
                            CurrencyCode = "NGN", Amount = 15101.50m, Status = CollectionStatus.Successful,
                            ConfirmedAt = DateTime.UtcNow, ProviderCode = "Test", PaymentMethod = PaymentMethod.BankTransfer });
                        break;
                }
                await db.SaveChangesAsync();
            }
            Assert.False((await DetailsAsync(client, scenario.TransferId)).CanCancel);
            using var response = await client.PostJsonAsync(CancelUrl(scenario), new CancelTransferRequestDto("Please cancel."));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertWalletAsync(scenario, 4898.50m, 15101.50m, 0);
        }
    }

    [DatabaseIntegrationFact]
    public async Task All_defined_business_statuses_can_report_without_financial_changes_and_retry_reuses_case()
    {
        using var client = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(client);
        Guid? ticketId = null;
        foreach (var status in Enum.GetValues<TransferStatus>())
        {
            await using (var db = Database())
                await db.Transfers.Where(x => x.Id == scenario.TransferId)
                    .ExecuteUpdateAsync(x => x.SetProperty(t => t.Status, status));
            var request = new ReportTransferRequestDto { Description = "Please investigate this business transfer." };
            using var response = await client.PostJsonAsync(ReportUrl(scenario), request);
            await response.EnsureSuccessWithBodyAsync();
            var report = (await response.ReadApiResponseAsync<SupportTicketDetailsDto>()).Data!;
            ticketId ??= report.Ticket.Id;
            Assert.Equal(ticketId, report.Ticket.Id);
            Assert.Equal(scenario.BusinessId, report.BusinessProfileId);
            Assert.Contains(report.Messages, x => x.Body.Contains("Recipient: Business recipient") &&
                x.Body.Contains($"Status: {status}") && x.Body.Contains("Total charge: 15101.50 NGN"));
            using var retry = await client.PostJsonAsync(ReportUrl(scenario), request);
            await retry.EnsureSuccessWithBodyAsync();
            var retried = (await retry.ReadApiResponseAsync<SupportTicketDetailsDto>()).Data!;
            Assert.Equal(report.Messages.Count, retried.Messages.Count);
        }
        await AssertWalletAsync(scenario, 4898.50m, 15101.50m, 0);
        await using var check = Database();
        Assert.Equal(1, await check.SupportTickets.CountAsync(x => x.TransferId == scenario.TransferId));
        Assert.False(await check.TransferDisputes.AnyAsync(x => x.TransferId == scenario.TransferId));
    }

    [DatabaseIntegrationFact]
    public async Task Late_external_payment_after_cancel_enters_existing_refund_review_without_wallet_credit()
    {
        using var client = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(client, TransferStatus.PendingPayment,
            BusinessFundingSource.ExternalCollection, reserved: false);
        Guid collectionId;
        await using (var db = Database())
        {
            var collection = new Collection { TransferId = scenario.TransferId, Reference = Reference("COL"),
                CurrencyCode = "NGN", Amount = 15101.50m, Status = CollectionStatus.Initiated,
                ProviderCode = "Test", PaymentMethod = PaymentMethod.BankTransfer };
            db.Collections.Add(collection);
            await db.SaveChangesAsync();
            collectionId = collection.Id;
        }
        using var cancel = await client.PostJsonAsync(CancelUrl(scenario), new CancelTransferRequestDto("No longer needed."));
        await cancel.EnsureSuccessWithBodyAsync();
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var collection = await db.Collections.Include(x => x.Transfer).SingleAsync(x => x.Id == collectionId);
            await scope.ServiceProvider.GetRequiredService<ICollectionStatusService>().ApplyTransitionAsync(
                collection, CollectionStatus.Successful,
                new CollectionStatusTransitionContext(Source: "BusinessActionsTest", Reason: "Synthetic late receipt."));
            await db.SaveChangesAsync();
        }
        var details = await DetailsAsync(client, scenario.TransferId);
        Assert.Equal(TransferStatus.RefundPending, details.Transfer.Status);
        Assert.False(details.CanCancel);
        Assert.Contains(details.Timeline, x => x.EventType == "LATE_COLLECTION_RECEIVED");
        await AssertWalletAsync(scenario, 20000m, 0m, 0);
    }

    [DatabaseIntegrationFact]
    public async Task Cancellation_holds_transfer_row_until_release_and_defeats_waiting_dispatch_claim()
    {
        using var client = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var gate = new TransferLockGate();
        await using var cancelling = Database(gate);
        await using var dispatching = Database();
        await dispatching.Database.OpenConnectionAsync(timeout.Token);
        var dispatchPid = await BackendPidAsync(dispatching, timeout.Token);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var service = CancellationService(scope.ServiceProvider, cancelling, scenario);
        var cancellation = service.CancelAsync(scenario.UserId, scenario.TransferId,
            new CancelTransferRequestDto("Cancellation wins."), timeout.Token);
        try
        {
            await gate.Locked.Task.WaitAsync(timeout.Token);
            var claim = ClaimDispatchAsync(dispatching, scenario.TransferId, timeout.Token);
            await WaitForDatabaseLockAsync(dispatchPid, timeout.Token);
            gate.Continue.TrySetResult(true);
            Assert.Equal(TransferStatus.Cancelled, (await cancellation).Transfer.Status);
            Assert.Equal(0, await claim);
        }
        finally { gate.Continue.TrySetResult(true); }
        await AssertWalletAsync(scenario, 20000m, 0m, 1);
    }

    [DatabaseIntegrationFact]
    public async Task Committed_dispatch_claim_defeats_waiting_cancellation_and_keeps_reservation()
    {
        using var client = fixture.CreateClient();
        var scenario = await CreateScenarioAsync(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var dispatching = Database();
        await using var claimTransaction = await dispatching.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
        Assert.Equal(1, await ClaimDispatchAsync(dispatching, scenario.TransferId, timeout.Token));
        await using var cancelling = Database();
        await cancelling.Database.OpenConnectionAsync(timeout.Token);
        var cancellationPid = await BackendPidAsync(cancelling, timeout.Token);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var cancellation = CancellationService(scope.ServiceProvider, cancelling, scenario)
            .CancelAsync(scenario.UserId, scenario.TransferId, new CancelTransferRequestDto("Too late."), timeout.Token);
        await WaitForDatabaseLockAsync(cancellationPid, timeout.Token);
        await claimTransaction.CommitAsync(timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cancellation);
        await AssertWalletAsync(scenario, 4898.50m, 15101.50m, 0);
        Assert.Equal(TransferStatus.Processing, (await DetailsAsync(client, scenario.TransferId)).Transfer.Status);
    }

    private async Task<Scenario> CreateScenarioAsync(
        HttpClient client, TransferStatus status = TransferStatus.PaymentReceived,
        BusinessFundingSource source = BusinessFundingSource.BusinessWallet, bool reserved = true)
    {
        var userId = await LoginAsync(client);
        await using var db = Database();
        var business = new BusinessProfile { OwnerUserId = userId, BusinessName = "Business actions test",
            CountryCode = "NG", KybStatus = KybStatus.Approved };
        var beneficiary = new BusinessBeneficiary { BusinessProfile = business,
            Name = "Business recipient", CountryCode = "NG", BeneficiaryType = BusinessBeneficiaryType.Individual };
        var bank = new BusinessBeneficiaryBankAccount { BusinessBeneficiary = beneficiary,
            CountryCode = "NG", CurrencyCode = "NGN", BankName = "Test bank",
            AccountName = "Business recipient", AccountNumber = "0123456789" };
        var quote = new TransferQuote { BusinessProfile = business, SourceCountryCode = "NG",
            DestinationCountryCode = "NG", SourceCurrencyCode = "NGN", DestinationCurrencyCode = "NGN",
            TransferType = TransferType.BusinessToConsumer, SourceAmount = 15000m,
            DestinationAmount = 15000m, FeeAmount = 101.50m, FeeCurrencyCode = "NGN",
            TotalPayableAmount = 15101.50m, ProviderRate = 1m, CustomerRate = 1m,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10), IsUsed = true };
        var transfer = new Transfer { BusinessProfile = business, BusinessBeneficiary = beneficiary,
            BusinessBeneficiaryBankAccount = bank, TransferQuote = quote, Reference = Reference("TR"),
            TransferType = TransferType.BusinessToConsumer, Purpose = TransferPurpose.SupplierPayment,
            SourceCountryCode = "NG", DestinationCountryCode = "NG",
            SourceCurrencyCode = "NGN", DestinationCurrencyCode = "NGN",
            SourceAmount = 15000m, DestinationAmount = 15000m, FeeAmount = 101.50m,
            FeeCurrencyCode = "NGN", TotalPayableAmount = 15101.50m, CustomerRate = 1m, ProviderRate = 1m,
            BusinessFundingSource = source, Status = status, RequestedByUserId = userId,
            ApprovalStatus = status == TransferStatus.PendingApproval ? BusinessApprovalStatus.Pending : BusinessApprovalStatus.NotRequired,
            CompletedAt = status == TransferStatus.Completed ? DateTime.UtcNow : null };
        var account = new FinancialAccount { OwnerType = FinancialAccountOwnerType.Business,
            OwnerId = business.Id, AccountCode = Reference("ACC"), AssetCode = "NGN",
            SettledBalance = 20000m, AvailableBalance = reserved ? 4898.50m : 20000m,
            HeldBalance = reserved ? 15101.50m : 0m };
        db.Transfers.Add(transfer);
        db.FinancialAccounts.Add(account);
        Guid? reservationId = null;
        if (reserved)
        {
            var reservation = new FinancialReservation { FinancialAccount = account,
                Reference = Reference("RES"), Type = FinancialReservationType.Transfer,
                RelatedEntityType = nameof(Transfer), RelatedEntityId = transfer.Id, Amount = 15101.50m };
            db.FinancialReservations.Add(reservation);
            reservationId = reservation.Id;
        }
        await db.SaveChangesAsync();
        SelectBusiness(client, business.Id);
        return new Scenario(userId, business.Id, transfer.Id, account.Id, reservationId);
    }

    private async Task<Guid> LoginAsync(HttpClient client)
    {
        var email = $"business-actions-{Guid.NewGuid():N}@example.test";
        const string password = "ReleaseCandidate!123";
        var registration = await client.RegisterAndConfirmAsync(
            fixture.Factory.Services, new RegisterRequestDto("Business", "Actions",
                email, password, "+12145550101", "CA", UserType.Business));

        // Business is a privileged role. Exercise the established real MFA
        // enrollment flow; do not disable authentication in the shared factory.
        using var loginResponse = await client.PostJsonAsync("/api/auth/login",
            new LoginRequestDto(email, password, "business-actions-device", "Business Actions Test"));
        await loginResponse.EnsureSuccessWithBodyAsync();
        var login = Assert.IsType<LoginResultDto>(
            (await loginResponse.ReadApiResponseAsync<LoginResultDto>()).Data);
        Assert.Equal(LoginStatuses.MfaEnrollmentRequired, login.Status);
        var challenge = Assert.IsType<MfaChallengeDto>(login.Challenge);
        Assert.Null(login.Authentication);

        using var setupResponse = await client.PostJsonAsync("/api/auth/mfa/enrollment/setup",
            new MfaEnrollmentSetupRequestDto(challenge.ChallengeId, challenge.ChallengeToken));
        await setupResponse.EnsureSuccessWithBodyAsync();
        var setup = Assert.IsType<MfaEnrollmentSetupDto>(
            (await setupResponse.ReadApiResponseAsync<MfaEnrollmentSetupDto>()).Data);
        using var confirmationResponse = await client.PostJsonAsync("/api/auth/mfa/enrollment/confirm",
            new MfaVerificationRequestDto(challenge.ChallengeId, challenge.ChallengeToken,
                GenerateTotp(setup.SharedKey, DateTimeOffset.UtcNow), MfaCodeTypes.Authenticator));
        await confirmationResponse.EnsureSuccessWithBodyAsync();
        var completion = Assert.IsType<MfaCompletionDto>(
            (await confirmationResponse.ReadApiResponseAsync<MfaCompletionDto>()).Data);
        client.UseBearerToken(completion.Authentication.AccessToken);
        return registration.UserId;
    }

    // Same six-digit, 30-second authenticator calculation used by MfaWorkflowTests.
    private static string GenerateTotp(string base32Key, DateTimeOffset timestamp)
    {
        var secret = DecodeBase32(base32Key);
        var counter = (ulong)(timestamp.ToUnixTimeSeconds() / 30);
        Span<byte> counterBytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(counterBytes, counter);
        using var hmac = new HMACSHA1(secret);
        var hash = hmac.ComputeHash(counterBytes.ToArray());
        var offset = hash[^1] & 0x0F;
        var binaryCode =
            ((hash[offset] & 0x7F) << 24) |
            (hash[offset + 1] << 16) |
            (hash[offset + 2] << 8) |
            hash[offset + 3];
        return (binaryCode % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    private static byte[] DecodeBase32(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var normalized = value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal)
            .TrimEnd('=').ToUpperInvariant();
        var result = new List<byte>(normalized.Length * 5 / 8);
        var buffer = 0;
        var bitsInBuffer = 0;
        foreach (var character in normalized)
        {
            var digit = alphabet.IndexOf(character);
            if (digit < 0)
                throw new InvalidOperationException("Authenticator key is not valid Base32.");
            buffer = (buffer << 5) | digit;
            bitsInBuffer += 5;
            if (bitsInBuffer < 8) continue;
            bitsInBuffer -= 8;
            result.Add((byte)(buffer >> bitsInBuffer));
            buffer &= (1 << bitsInBuffer) - 1;
        }
        if (result.Count == 0)
            throw new InvalidOperationException("Authenticator key is empty.");
        return result.ToArray();
    }

    private static AppDbContext Database(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(DatabaseIntegrationTestEnvironment.ConnectionString!)
            .AddInterceptors(interceptors).Options);

    private static BusinessTransferService CancellationService(
        IServiceProvider services, AppDbContext db, Scenario scenario) =>
        ActivatorUtilities.CreateInstance<BusinessTransferService>(services, db,
            new BusinessAccessService(db, new SelectedBusiness(scenario.BusinessId)),
            new TransferStatusService(db, services.GetRequiredService<IEmbeddedWebhookOutboxStager>()),
            new FinancialReservationService(db, services.GetRequiredService<IOutboundFundsRestrictionService>()),
            ActivatorUtilities.CreateInstance<ComplianceDailyLimitService>(services, db),
            new ComplianceGateService(db));

    // Exercise the durable conditional Processing claim used before the provider
    // POST in PayoutService. No provider adapter is called by these lock tests.
    private static Task<int> ClaimDispatchAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        db.Transfers.Where(x => x.Id == id && x.Status == TransferStatus.PaymentReceived &&
            !x.IsDeleted && !x.IsComplianceHold && !x.IsOperationalHold)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, TransferStatus.Processing), ct);

    private static Task<int> BackendPidAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(ct);

    private static async Task WaitForDatabaseLockAsync(int pid, CancellationToken ct)
    {
        await using var observer = Database();
        while (!await observer.Database.SqlQuery<bool>(
            $"SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = {pid} AND wait_event_type = 'Lock') AS \"Value\"")
            .SingleAsync(ct))
            await Task.Delay(20, ct);
    }

    private static async Task AssertWalletAsync(Scenario scenario, decimal available, decimal held, int releases)
    {
        await using var db = Database();
        var account = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == scenario.AccountId);
        Assert.Equal(20000m, account.SettledBalance);
        Assert.Equal(available, account.AvailableBalance);
        Assert.Equal(held, account.HeldBalance);
        Assert.Equal(releases, await db.LedgerTransactions.CountAsync(x =>
            x.RelatedEntityId == scenario.TransferId && x.Type == LedgerTransactionType.ReservationRelease));
    }

    private static async Task<BusinessTransferDetailsDto> DetailsAsync(HttpClient client, Guid transferId)
    {
        using var response = await client.GetAsync($"/api/business/transfers/{transferId}");
        await response.EnsureSuccessWithBodyAsync();
        return (await response.ReadApiResponseAsync<BusinessTransferDetailsDto>()).Data!;
    }

    private static void SelectBusiness(HttpClient client, Guid businessId)
    {
        client.DefaultRequestHeaders.Remove(HttpBusinessContextAccessor.HeaderName);
        client.DefaultRequestHeaders.Add(HttpBusinessContextAccessor.HeaderName, businessId.ToString());
    }
    private static string Reference(string prefix) => $"TEST-{prefix}-{Guid.NewGuid():N}";
    private static string CancelUrl(Scenario scenario) => $"/api/business/transfers/{scenario.TransferId}/cancel";
    private static string ReportUrl(Scenario scenario) => $"/api/support/transfers/{scenario.TransferId}/reports";
    private sealed record Scenario(Guid UserId, Guid BusinessId, Guid TransferId, Guid AccountId, Guid? ReservationId);
    private sealed class SelectedBusiness(Guid id) : IBusinessContextAccessor
    {
        public Guid? GetSelectedBusinessProfileId() => id;
    }
    private sealed class TransferLockGate : DbCommandInterceptor
    {
        private int _lockQuerySeen;
        private int _paused;
        public TaskCompletionSource<bool> Locked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                Volatile.Write(ref _lockQuerySeen, 1);
            return ValueTask.FromResult(result);
        }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            // Pause only when the following eligibility query starts: the
            // FOR UPDATE result has now been materialized and its row lock held.
            if (Volatile.Read(ref _lockQuerySeen) == 1 &&
                Interlocked.Exchange(ref _paused, 1) == 0)
            {
                Locked.TrySetResult(true);
                await Continue.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
