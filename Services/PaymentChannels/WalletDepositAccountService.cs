using System.Data;
using System.Text.Json;
using KorridorX.Data;
using KorridorX.Dtos.PaymentChannels;
using KorridorX.Dtos.Payments;
using KorridorX.Dtos.Wallets;
using KorridorX.Exceptions;
using KorridorX.Models.Audit;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Notifications;
using KorridorX.Models.Payments;
using KorridorX.Models.Providers;
using KorridorX.Providers.Remittance;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.EmbeddedFinance;
using KorridorX.Services.BusinessTransfers;
using KorridorX.Services.Notifications;
using KorridorX.Services.Providers;
using KorridorX.Services.Wallets;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.PaymentChannels;

/// <summary>Dedicated receiving accounts. Provisioning never credits a wallet.</summary>
public sealed class WalletDepositAccountService(AppDbContext db, PaymentChannelService channels,
    WalletFundingContextService contexts, IProviderWalletResolver wallets, IBlaaizApiClient api,
    IRemittanceProvider provider, IConsumerWalletFundingCreditService credits, INotificationQueueService notifications)
{
    public async Task<WalletDepositAccountDto?> GetAsync(Guid user, Guid walletId, Guid channelId, bool business,
        bool refresh, CancellationToken ct)
    {
        var context = await contexts.LoadAsync(user, walletId, business, false, false, ct);
        var channel = await db.PaymentChannels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId && x.Environment == channels.EnvironmentName, ct);
        if (channel is null) return null;
        var row = await db.WalletDepositAccounts.SingleOrDefaultAsync(x => x.FinancialAccountId == walletId &&
            x.ProviderWalletConfigurationId == channel.ProviderWalletConfigurationId && x.Environment == channels.EnvironmentName && !x.IsDeleted, ct);
        if (row is null) return null;
        if (channel.CapabilityCode == BlaaizChannelCapabilities.BusinessPrincipalVirtualAccount &&
            row.PaymentChannelId != channelId)
            return null; // Never disclose a prior business-customer account as the principal's receiving details.
        if (channel.CapabilityCode == BlaaizChannelCapabilities.BusinessPrincipalVirtualAccount)
            await EnsureBusinessPrincipalMappingCurrentAsync(row, context.OwnerId, ct);
        EnsureConnection(row);
        if (refresh)
        {
            var found = await FetchStateAsync(row, ct);
            // An explicit status check can also recover the notice for an account
            // that became ready before ready notifications were introduced.
            if (found is not null || row.Status == "Active") await SaveStateAndNotifyAsync(row, found, ct);
        }
        return ToDto(row, channelId);
    }

    public async Task<WalletDepositAccountDto> ProvisionAsync(Guid user, Guid walletId, Guid channelId,
        bool business, CancellationToken ct, bool principalHolderConsent = false)
    {
        var context = await contexts.LoadAsync(user, walletId, business, true, true, ct);
        var choice = await channels.RequireDepositAsync(channelId, context.CountryCode, context.Wallet.AssetCode,
            business, true, PaymentMethod.VirtualAccount, 0, ct)
            ?? throw new InvalidOperationException("Select an active bank-account deposit channel.");
        BusinessPrincipalReceivingAccountPolicy.RequireCorrectRoute(business, context.Wallet.AssetCode, choice.Capability.Code);
        var principalRoute = choice.Capability.Code == BlaaizChannelCapabilities.BusinessPrincipalVirtualAccount;
        var principal = principalRoute
            ? await contexts.EnsureBusinessPrincipalReceivingAccountAsync(context, user, principalHolderConsent, ct)
            : null;
        var compliance = principal is not null ? principal.IndividualCompliance : await contexts.EnsureComplianceAsync(context, ct);
        var providerContextProfileId = principal?.CustomerProfileId ?? context.CustomerProfileId ?? context.OwnerId;
        if (principal is not null)
        {
            // This is a read-only call against the ACTUAL configured Blaaiz connection.
            // Never assume the local provider-customer mapping belongs to production.
            var liveIndividual = await api.GetCustomerAsync(compliance.ProviderCustomerId, principal.CustomerProfileId, ct);
            BusinessPrincipalReceivingAccountPolicy.RequireVerifiedProviderCustomer(
                compliance.ProviderCustomerId, liveIndividual.Data.Data.Id, liveIndividual.Data.Data.Type,
                liveIndividual.Data.Data.VerificationStatus, "individual");
            var businessCompliance = await contexts.EnsureComplianceAsync(context, ct);
            var liveBusiness = await api.GetBusinessCustomerAsync(businessCompliance.ProviderCustomerId, context.OwnerId, ct);
            BusinessPrincipalReceivingAccountPolicy.RequireVerifiedProviderCustomer(
                businessCompliance.ProviderCustomerId, liveBusiness.Data.Data.Id, liveBusiness.Data.Data.Type,
                liveBusiness.Data.Data.VerificationStatus, "business");
        }
        // Only new/retryable consumer USD creation needs identification. An
        // existing pending account must retain its lookup-only recovery path.
        var consumerUsd = !business && context.Wallet.AssetCode == "USD";
        var consumerUsdCreationConfirmed = false;
        if (consumerUsd)
        {
            var holder = await RequireConsumerUsdContextAsync(user, walletId, channelId, ct);
            if (holder.ProviderCustomerId != compliance.ProviderCustomerId || holder.Context.CustomerProfileId != context.CustomerProfileId)
                throw new InvalidOperationException("The receiving-account holder changed. Refresh before continuing.");
            if (await CanCollectConsumerIdentificationAsync(holder, ct))
            {
                RequireConsumerIdentificationPresent(await ReadConsumerUsdIdentityAsync(holder, ct));
                consumerUsdCreationConfirmed = true;
            }
        }
        WalletDepositAccount row; var newRequest = false;
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            // Lock the FINANCIAL wallet first: a second provider customer or
            // concurrent primary-owner change must not create another live account.
            var walletLockKey = "WalletDepositAccount:FinancialWallet:" + channels.EnvironmentName + ":" + walletId + ":" + choice.Wallet.Id;
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({walletLockKey}, 0))", ct);
            var lockKey = "WalletDepositAccount:" + channels.EnvironmentName + ":" + choice.Wallet.ProviderWalletId + ":" + compliance.ProviderCustomerId;
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
            var walletAccount = await db.WalletDepositAccounts.SingleOrDefaultAsync(x =>
                x.FinancialAccountId == walletId && x.Environment == channels.EnvironmentName &&
                x.ProviderWalletConfigurationId == choice.Wallet.Id, ct);
            if (walletAccount is not null &&
                (walletAccount.IsDeleted || walletAccount.ProviderCustomerId != compliance.ProviderCustomerId ||
                 walletAccount.ProviderWalletId != choice.Wallet.ProviderWalletId ||
                 principalRoute && walletAccount.PaymentChannelId != channelId))
                throw new InvalidOperationException("A receiving account is already associated with this wallet using a different identity or route. Contact support for reconciliation; no new account was requested.");
            var existing = await db.WalletDepositAccounts.SingleOrDefaultAsync(x => x.Environment == channels.EnvironmentName &&
                x.ProviderWalletId == choice.Wallet.ProviderWalletId && x.ProviderCustomerId == compliance.ProviderCustomerId, ct);
            if (existing is not null)
            {
                if (existing.IsDeleted || existing.FinancialAccountId != walletId) throw new InvalidOperationException("This provider customer/wallet already belongs to another deposit account. Contact support; it will not be reassigned.");
                EnsureConnection(existing); row = existing;
                if (row.Status != "Active" && row.CanRetryCreation &&
                    (!consumerUsd || ConsumerUsdIdentificationPolicy.CanCollect(row.Status, row.CanRetryCreation)))
                {
                    if (consumerUsd && !consumerUsdCreationConfirmed)
                        throw new InvalidOperationException("Receiving-account status changed. Refresh before retrying setup.");
                    row.CanRetryCreation = false; row.Status = "Creating"; row.FailureReason = null;
                    row.LastUpdatedAt = DateTime.UtcNow; newRequest = true;
                }
            }
            else
            {
                if (consumerUsd && !consumerUsdCreationConfirmed)
                    throw new InvalidOperationException("Receiving-account status changed. Refresh before starting setup.");
                row = new WalletDepositAccount { FinancialAccountId = walletId, PaymentChannelId = channelId,
                    ProviderWalletConfigurationId = choice.Wallet.Id, ProviderWalletId = choice.Wallet.ProviderWalletId,
                    ProviderCustomerId = compliance.ProviderCustomerId, AssetCode = context.Wallet.AssetCode,
                    Environment = channels.EnvironmentName, ConnectionKey = wallets.ConnectionKey, CreatedByUserId = user };
                db.WalletDepositAccounts.Add(row);
                channels.Record(choice, "WalletDepositAccount", row.Id, context.CountryCode, business, context.OwnerId, walletId, null);
                if (principal is not null)
                    db.AuditLogs.Add(new AuditLog { UserId = user, Category = "BusinessFunding",
                        Action = "BUSINESS_PRINCIPAL_RECEIVING_ACCOUNT_AUTHORIZED", EntityName = nameof(WalletDepositAccount),
                        EntityId = row.Id.ToString(), MetadataJson = JsonSerializer.Serialize(new {
                            businessProfileId = context.OwnerId, financialAccountId = walletId, principalUserId = principal.OwnerUserId,
                            principalCustomerProfileId = principal.CustomerProfileId, channelId,
                            currencyCode = context.Wallet.AssetCode, consent = principalHolderConsent,
                            holderIsIndividual = true, intendedCreditOwner = "Business", environment = channels.EnvironmentName }) });
                newRequest = true;
            }
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        if (row.Status == "Active")
        {
            await SaveStateAndNotifyAsync(row, null, ct);
            return ToDto(row, channelId);
        }
        // Route is committed BEFORE external submission. A timeout only permits a lookup,
        // not a second creation. Explicit provider rejections may be retried after lookup.
        if (!newRequest)
        {
            var current = await FetchStateAsync(row, ct);
            if (current is not null) await SaveStateAndNotifyAsync(row, current, ct);
            return ToDto(row, channelId);
        }
        try
        {
            await channels.ValidateInitiationAsync("WalletDepositAccount", row.Id, ct);
            if (principal is not null) await EnsureBusinessPrincipalMappingCurrentAsync(row, context.OwnerId, ct);
            var selectedWallet = await wallets.SelectAsync("WalletDepositAccount", row.Id, "BLAAIZ", row.AssetCode,
                null, ProviderWalletResolver.Collection, false, ct);
            if (selectedWallet != row.ProviderWalletId) throw new InvalidOperationException("Provider wallet selection changed. Provisioning was stopped.");
        }
        catch
        {
            // Nothing has been submitted externally. Permit a guarded retry
            // after configuration is restored; it still performs a lookup first.
            row.Status = "Failed"; row.CanRetryCreation = true; row.LastCheckedAt = DateTime.UtcNow;
            row.FailureReason = "The selected channel or provider wallet is unavailable. No account creation request was sent.";
            await db.SaveChangesAsync(CancellationToken.None); throw;
        }
        try
        {
            // Check an existing account first on retry. New customer/wallet pairs use creation once.
            if (row.LastCheckedAt.HasValue)
            {
                var previous = await FetchStateAsync(row, ct);
                if (previous is not null) { await SaveStateAndNotifyAsync(row, previous, ct); return ToDto(row, channelId); }
            }
            var response = await api.CreateVirtualBankAccountAsync(new BlaaizVirtualBankAccountRequest
                { WalletId = row.ProviderWalletId, CustomerId = row.ProviderCustomerId }, providerContextProfileId, ct);
            await SaveStateAndNotifyAsync(row,
                BlaaizVirtualAccountState.ParseResponse(response.RawResponseJson, row.ProviderWalletId, row.ProviderCustomerId, row.AssetCode), ct);
            return ToDto(row, channelId);
        }
        catch (ProviderIntegrationException ex)
        {
            row.LastCheckedAt = DateTime.UtcNow;
            if (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                var current = await FetchStateAsync(row, ct);
                if (current is not null) { await SaveStateAndNotifyAsync(row, current, ct); return ToDto(row, channelId); }
            }
            row.CanRetryCreation = ex.ProviderStatusCode is 400 or 401 or 403 or 404 or 422;
            row.Status = row.CanRetryCreation ? "Failed" : "Creating";
            row.FailureReason = row.CanRetryCreation ? "The provider rejected account setup. Review verification and required customer fields with support, then retry." : "Provider outcome is not yet known. Check account status; do not create a duplicate.";
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<ConsumerWalletIdentificationDto?> GetUsdConsumerIdentificationTypeAsync(
        Guid user, Guid walletId, Guid channelId, CancellationToken ct)
    {
        var holder = await RequireConsumerUsdContextAsync(user, walletId, channelId, ct);
        if (!await CanCollectConsumerIdentificationAsync(holder, ct)) return null;
        var customer = await ReadConsumerUsdIdentityAsync(holder, ct);
        if (customer.TinPresence == BlaaizTinPresence.Present) return null;
        RequireConsumerIdentificationKnown(customer);
        return await ConsumerIdentificationRequirementAsync(holder, ct);
    }

    public async Task SubmitUsdConsumerIdentificationAsync(Guid user, Guid walletId, Guid channelId,
        string? identificationValue, bool identificationDisclosureConsent, CancellationToken ct)
    {
        if (!identificationDisclosureConsent)
            throw new InvalidOperationException("Consent is required before securely sharing identification with the receiving-account provider.");
        var holder = await RequireConsumerUsdContextAsync(user, walletId, channelId, ct);
        await RequireConsumerIdentificationCollectionAsync(holder, ct);
        var customer = await ReadConsumerUsdIdentityAsync(holder, ct);
        RequireConsumerIdentificationMissing(customer);
        var requirement = await ConsumerIdentificationRequirementAsync(holder, ct);
        var value = ConsumerUsdIdentificationPolicy.ValidateValue(identificationValue, requirement);

        // No local transaction or stored identifier: recheck the owner, route,
        // lifecycle and live provider immediately before the null-only PUT.
        var current = await RequireConsumerUsdContextAsync(user, walletId, channelId, ct);
        RequireSameConsumerHolder(holder, current);
        await RequireConsumerIdentificationCollectionAsync(current, ct);
        RequireConsumerIdentificationMissing(await ReadConsumerUsdIdentityAsync(current, ct));
        var updated = await api.UpdateIndividualCustomerTinAsync(current.ProviderCustomerId, value,
            current.Context.CustomerProfileId!.Value, ct);
        if (updated.Data?.Data is not { } updatedCustomer)
            throw new InvalidOperationException("The provider's identification update could not be confirmed. Check its status before continuing.");
        BusinessPrincipalReceivingAccountPolicy.RequireVerifiedProviderCustomer(current.ProviderCustomerId,
            updatedCustomer.Id, updatedCustomer.Type, updatedCustomer.VerificationStatus, "individual");
        if (updatedCustomer.Country is not null)
            ConsumerUsdIdentificationPolicy.RequireIdentity(updatedCustomer, current.ProviderCustomerId, current.Context.CountryCode);
        // A successful PUT may omit the sensitive field. Confirm presence using
        // a fresh, typed GET; never infer it from a redacted RawResponseJson.
        RequireConsumerIdentificationPresent(await ReadConsumerUsdIdentityAsync(current, ct));
        RequireSameConsumerHolder(current, await RequireConsumerUsdContextAsync(user, walletId, channelId, ct));
    }

    private async Task<ConsumerUsdHolder> RequireConsumerUsdContextAsync(Guid user, Guid walletId, Guid channelId,
        CancellationToken ct)
    {
        var context = await contexts.LoadAsync(user, walletId, false, true, true, ct);
        if (context.Wallet.AssetCode != "USD" || context.CustomerProfileId is not { } profileId ||
            !await db.CustomerProfiles.AsNoTracking().AnyAsync(x => x.Id == profileId && x.UserId == user &&
                x.CustomerType == CustomerType.Individual && !x.IsDeleted, ct))
            throw new InvalidOperationException("Identification is available only for your individual USD receiving wallet.");
        // LoadAsync can return an already-tracked wallet. Check the persisted
        // ownership/status again so a concurrent freeze is not hidden by it.
        if (!await db.FinancialAccounts.AsNoTracking().AnyAsync(x => x.Id == walletId && x.OwnerId == user &&
            x.OwnerType == FinancialAccountOwnerType.User && x.AccountType == FinancialAccountType.Customer &&
            x.AssetCode == "USD" && x.Status == FinancialAccountStatus.Active && !x.IsDeleted, ct))
            throw new InvalidOperationException("The individual USD wallet must still be active before identification can be submitted.");
        var choice = await channels.RequireDepositAsync(channelId, context.CountryCode, "USD", false,
            true, PaymentMethod.VirtualAccount, 0, ct)
            ?? throw new InvalidOperationException("Select an active individual USD receiving channel.");
        if (choice.Capability.Code != BlaaizChannelCapabilities.VirtualAccount)
            throw new InvalidOperationException("Select an individual USD receiving channel.");
        var compliance = await contexts.EnsureComplianceAsync(context, ct);
        if (await db.SignaVerificationAttempts.AsNoTracking().AnyAsync(x => x.CustomerProfileId == profileId && x.IsCurrent &&
            (x.IsDeleted || x.SessionStatus != SignaVerificationSessionStatus.Approved ||
             x.AssociationStatus != SignaCustomerAssociationStatus.Linked && x.AssociationStatus != SignaCustomerAssociationStatus.AlreadyVerified ||
             x.ProviderCustomerId != compliance.ProviderCustomerId), ct))
            throw new InvalidOperationException("Complete hosted identity verification and its provider association before setting up receiving details.");
        return new(context, choice, compliance.ProviderCustomerId, wallets.ConnectionKey);
    }

    private async Task<bool> CanCollectConsumerIdentificationAsync(ConsumerUsdHolder holder, CancellationToken ct)
    {
        var rows = await db.WalletDepositAccounts.AsNoTracking().Where(x =>
            x.FinancialAccountId == holder.Context.Wallet.Id && x.Environment == channels.EnvironmentName).ToListAsync(ct);
        if (rows.Count > 1) throw new InvalidOperationException("Several receiving-account records require review before identification can be submitted.");
        var row = rows.SingleOrDefault();
        if (row is not null)
        {
            EnsureConnection(row);
            if (row.IsDeleted || row.AssetCode != "USD" || row.ProviderCustomerId != holder.ProviderCustomerId ||
                row.ProviderWalletConfigurationId != holder.Choice.Wallet.Id || row.ProviderWalletId != holder.Choice.Wallet.ProviderWalletId)
                throw new InvalidOperationException("The receiving account belongs to a different identity or route. Contact support before continuing.");
        }
        if (await db.WalletDepositAccounts.AsNoTracking().AnyAsync(x => x.Environment == channels.EnvironmentName &&
            x.ProviderWalletId == holder.Choice.Wallet.ProviderWalletId && x.ProviderCustomerId == holder.ProviderCustomerId &&
            x.FinancialAccountId != holder.Context.Wallet.Id, ct))
            throw new InvalidOperationException("This provider identity and route already belong to another receiving account.");
        return ConsumerUsdIdentificationPolicy.CanCollect(row?.Status, row?.CanRetryCreation ?? false);
    }

    private async Task RequireConsumerIdentificationCollectionAsync(ConsumerUsdHolder holder, CancellationToken ct)
    {
        if (!await CanCollectConsumerIdentificationAsync(holder, ct))
            throw new InvalidOperationException("Receiving-account setup has already started. Check its status instead of submitting identification again.");
    }

    private async Task<BlaaizCustomerData> ReadConsumerUsdIdentityAsync(ConsumerUsdHolder holder, CancellationToken ct)
    {
        var result = await api.GetCustomerAsync(holder.ProviderCustomerId, holder.Context.CustomerProfileId!.Value, ct);
        var customer = result.Data?.Data
            ?? throw new InvalidOperationException("The provider's receiving-account holder could not be confirmed.");
        ConsumerUsdIdentificationPolicy.RequireIdentity(customer, holder.ProviderCustomerId, holder.Context.CountryCode);
        return customer;
    }

    private async Task<ConsumerWalletIdentificationDto> ConsumerIdentificationRequirementAsync(ConsumerUsdHolder holder, CancellationToken ct)
    {
        var info = await api.GetIndividualIdentificationTypeAsync(holder.ProviderCustomerId, holder.Context.CustomerProfileId!.Value, ct);
        var requirement = info.Data?.ResolvedIdentification
            ?? throw new InvalidOperationException("The provider's identification requirement could not be confirmed.");
        return ConsumerUsdIdentificationPolicy.Requirement(requirement, holder.Context.CountryCode);
    }

    private static void RequireSameConsumerHolder(ConsumerUsdHolder expected, ConsumerUsdHolder current)
    {
        if (expected.Context.CustomerProfileId != current.Context.CustomerProfileId ||
            expected.ProviderCustomerId != current.ProviderCustomerId || expected.Context.CountryCode != current.Context.CountryCode ||
            expected.Choice.Wallet.Id != current.Choice.Wallet.Id || expected.Choice.Wallet.ProviderWalletId != current.Choice.Wallet.ProviderWalletId ||
            expected.ConnectionKey != current.ConnectionKey)
            throw new InvalidOperationException("The receiving-account identity or route changed. Check its status before continuing.");
    }

    private static void RequireConsumerIdentificationKnown(BlaaizCustomerData customer)
    {
        if (customer.TinPresence == BlaaizTinPresence.Unknown)
            throw new InvalidOperationException("The provider could not confirm your identification status. Check receiving-account status or contact support before continuing.");
    }

    private static void RequireConsumerIdentificationMissing(BlaaizCustomerData customer)
    {
        RequireConsumerIdentificationKnown(customer);
        if (customer.TinPresence != BlaaizTinPresence.Missing)
            throw new InvalidOperationException("Your identification is already present. Check receiving-account status and continue setup without submitting it again.");
    }

    private static void RequireConsumerIdentificationPresent(BlaaizCustomerData customer)
    {
        RequireConsumerIdentificationKnown(customer);
        if (customer.TinPresence != BlaaizTinPresence.Present)
            throw new InvalidOperationException("Complete the required USD identification step before receiving-account setup.");
    }

    private sealed record ConsumerUsdHolder(WalletFundingContext Context, PaymentChannelChoice Choice,
        string ProviderCustomerId, string ConnectionKey);

    /// <summary>
    /// Resolve the provider's country-specific identification label for a USD
    /// primary-holder account. The holder, channel and both verified customer
    /// identities are checked server-side; the browser cannot select a customer.
    /// </summary>
    public async Task<PrincipalHolderIdentificationTypeDto> GetUsdPrincipalIdentificationTypeAsync(
        Guid user, Guid walletId, Guid channelId, bool principalHolderConsent,
        CancellationToken ct)
    {
        var principal = await RequireVerifiedUsdPrincipalAsync(
            user, walletId, channelId, principalHolderConsent, ct);
        var info = await api.GetIndividualIdentificationTypeAsync(
            principal.IndividualCompliance.ProviderCustomerId, principal.CustomerProfileId, ct);
        return VerifiedIdentificationType(info.Data.ResolvedIdentification);
    }

    /// <summary>
    /// Pass a holder-supplied USD identification value directly to Blaaiz. No
    /// local customer profile, payment record, audit log or response contains it.
    /// This does not create an account or credit a wallet.
    /// </summary>
    public async Task SubmitUsdPrincipalIdentificationAsync(
        Guid user, Guid walletId, Guid channelId, string? identificationValue,
        bool principalHolderConsent, bool identificationDisclosureConsent, CancellationToken ct)
    {
        if (!identificationDisclosureConsent)
            throw new InvalidOperationException("The primary holder must consent to securely sharing their identification with the receiving-account provider.");

        var principal = await RequireVerifiedUsdPrincipalAsync(
            user, walletId, channelId, principalHolderConsent, ct);
        var info = await api.GetIndividualIdentificationTypeAsync(
            principal.IndividualCompliance.ProviderCustomerId, principal.CustomerProfileId, ct);
        var type = VerifiedIdentificationType(info.Data.ResolvedIdentification);
        var value = identificationValue?.Trim() ?? "";
        if (value.Length < 4 || value.Length > 64 ||
            value.Any(c => !(char.IsLetterOrDigit(c) || c is ' ' or '-' or '/')))
            throw new InvalidOperationException($"Enter a valid {type.Label} without unsupported characters.");
        // For an NG individual, Blaaiz's 'tin' means the eleven-digit BVN.
        if (type.CountryCode == "NG" && (value.Length != 11 || value.Any(c => c < '0' || c > '9')))
            throw new InvalidOperationException("A Nigerian primary holder must enter a valid 11-digit BVN.");

        var updated = await api.UpdateIndividualCustomerTinAsync(
            principal.IndividualCompliance.ProviderCustomerId, value, principal.CustomerProfileId, ct);
        BusinessPrincipalReceivingAccountPolicy.RequireVerifiedProviderCustomer(
            principal.IndividualCompliance.ProviderCustomerId,
            updated.Data.Data.Id, updated.Data.Data.Type,
            updated.Data.Data.VerificationStatus, "individual");
    }

    private static PrincipalHolderIdentificationTypeDto VerifiedIdentificationType(
        BlaaizIdentificationTypeData info)
    {
        if (string.IsNullOrWhiteSpace(info.Label) ||
            info.Country is null || info.Country.Length != 2 ||
            !string.Equals(info.CustomerType, "individual", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The receiving-account provider did not return a valid individual identification requirement. Contact support before submitting identification.");
        return new PrincipalHolderIdentificationTypeDto(info.Label.Trim(), info.Country.ToUpperInvariant());
    }

    private async Task<VerifiedBusinessPrincipal> RequireVerifiedUsdPrincipalAsync(
        Guid user, Guid walletId, Guid channelId, bool principalHolderConsent,
        CancellationToken ct)
    {
        var context = await contexts.LoadAsync(user, walletId, true, true, true, ct);
        if (context.Wallet.AssetCode != "USD")
            throw new InvalidOperationException("The additional identification workflow is only available for USD business receiving accounts.");
        var choice = await channels.RequireDepositAsync(channelId, context.CountryCode, "USD",
            true, true, PaymentMethod.VirtualAccount, 0, ct)
            ?? throw new InvalidOperationException("Select an active USD bank-account deposit channel.");
        if (choice.Capability.Code != BlaaizChannelCapabilities.BusinessPrincipalVirtualAccount)
            throw new InvalidOperationException("USD identification requires the verified primary-holder channel.");
        var principal = await contexts.EnsureBusinessPrincipalReceivingAccountAsync(
            context, user, principalHolderConsent, ct);
        var individual = await api.GetCustomerAsync(
            principal.IndividualCompliance.ProviderCustomerId, principal.CustomerProfileId, ct);
        BusinessPrincipalReceivingAccountPolicy.RequireVerifiedProviderCustomer(
            principal.IndividualCompliance.ProviderCustomerId, individual.Data.Data.Id,
            individual.Data.Data.Type, individual.Data.Data.VerificationStatus, "individual");
        var business = await contexts.EnsureComplianceAsync(context, ct);
        var businessIdentity = await api.GetBusinessCustomerAsync(business.ProviderCustomerId, context.OwnerId, ct);
        BusinessPrincipalReceivingAccountPolicy.RequireVerifiedProviderCustomer(
            business.ProviderCustomerId, businessIdentity.Data.Data.Id,
            businessIdentity.Data.Data.Type, businessIdentity.Data.Data.VerificationStatus, "business");
        return principal;
    }

    private async Task<BlaaizVirtualAccountState?> FetchStateAsync(WalletDepositAccount row, CancellationToken ct)
    {
        EnsureConnection(row);
        var response = await api.GetVirtualBankAccountsAsync(row.ProviderWalletId, row.ProviderCustomerId, row.FinancialAccountId, ct);
        using var doc = JsonDocument.Parse(response.RawResponseJson);
        var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
        if (data.ValueKind == JsonValueKind.Array && data.GetArrayLength() == 0) return null;
        return BlaaizVirtualAccountState.ParseResponse(response.RawResponseJson, row.ProviderWalletId, row.ProviderCustomerId, row.AssetCode);
    }

    private async Task SaveStateAndNotifyAsync(WalletDepositAccount row, BlaaizVirtualAccountState? state, CancellationToken ct)
    {
        // Creation, explicit lookups and ready webhooks share one durable notice.
        // Save the verified account state and notification intent atomically, and
        // serialize competing contexts before checking whether the notice exists.
        var previouslyTrackedNotices = db.ChangeTracker.Entries<NotificationMessage>()
            .Select(x => x.Entity.Id).ToHashSet();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var key = "WalletReceivingAccountNotice:" + row.Id.ToString("N");
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
            await db.Entry(row).ReloadAsync(ct);
            EnsureConnection(row);
            if (row.IsDeleted) throw new InvalidOperationException("This receiving account is unavailable.");
            if (state is not null) ApplyState(row, state);

            var accountId = row.Id.ToString();
            // Soft-deleted messages still prove that the event was already queued.
            if (row.Status == "Active" && !await db.NotificationMessages.AsNoTracking().AnyAsync(x =>
                    x.RelatedEntityType == WalletActivityNotificationFactory.ReceivingAccountEntityType &&
                    x.RelatedEntityId == accountId, ct))
            {
                var owner = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == row.FinancialAccountId, ct);
                if (owner.IsDeleted || owner.AccountType != FinancialAccountType.Customer || owner.AssetCode != row.AssetCode ||
                    owner.OwnerType is not (FinancialAccountOwnerType.User or FinancialAccountOwnerType.Business))
                    throw new InvalidOperationException("The receiving-account owner is unavailable.");

                var notice = WalletActivityNotificationFactory.ReceivingAccountReady(row);
                if (owner.OwnerType == FinancialAccountOwnerType.Business)
                {
                    var businessOwner = await db.BusinessProfiles.AsNoTracking()
                        .Where(x => x.Id == owner.OwnerId && !x.IsDeleted)
                        .Select(x => x.OwnerUserId).SingleAsync(ct);
                    var members = await db.BusinessUsers.AsNoTracking().Where(x =>
                            x.BusinessProfileId == owner.OwnerId && x.IsActive && !x.IsDeleted)
                        .Select(x => new { x.UserId, x.Role, x.Permissions }).ToListAsync(ct);
                    var recipients = members.Where(x =>
                            ((x.Permissions == BusinessPermission.None ? BusinessAccessService.DefaultPermissions(x.Role) : x.Permissions)
                                & BusinessPermission.ViewWallets) == BusinessPermission.ViewWallets)
                        .Select(x => x.UserId).Append(businessOwner).Distinct();
                    foreach (var recipient in recipients)
                        await notifications.QueueUserAsync(recipient, notice.Subject, notice.Body,
                            WalletActivityNotificationFactory.ReceivingAccountEntityType, row.Id, ct);
                }
                else
                    await notifications.QueueUserAsync(owner.OwnerId, notice.Subject, notice.Body,
                        WalletActivityNotificationFactory.ReceivingAccountEntityType, row.Id, ct);
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            // The outer webhook handler may save a failed receipt after this
            // rollback. Never let that save persist an uncommitted ready notice.
            foreach (var entry in db.ChangeTracker.Entries<NotificationMessage>()
                         .Where(x => !previouslyTrackedNotices.Contains(x.Entity.Id) &&
                             x.Entity.RelatedEntityType == WalletActivityNotificationFactory.ReceivingAccountEntityType &&
                             x.Entity.RelatedEntityId == row.Id.ToString()).ToArray())
                entry.State = EntityState.Detached;
            await db.Entry(row).ReloadAsync(CancellationToken.None);
            throw;
        }
    }

    private void EnsureConnection(WalletDepositAccount row)
    {
        if (row.Environment != channels.EnvironmentName || row.ConnectionKey != wallets.ConnectionKey)
            throw new InvalidOperationException("This receiving account belongs to a previous provider connection. Reconcile it before further use; bank details are not being reused across connections.");
    }

    private async Task EnsureBusinessPrincipalMappingCurrentAsync(WalletDepositAccount row, Guid businessId, CancellationToken ct)
    {
        var principalUserId = await db.BusinessProfiles.AsNoTracking().Where(x => x.Id == businessId && !x.IsDeleted)
            .Select(x => x.OwnerUserId).SingleOrDefaultAsync(ct);
        if (principalUserId == Guid.Empty || !await db.ProviderCustomers.AsNoTracking().AnyAsync(x =>
                !x.IsDeleted && x.ProviderCode == ProviderCode.Blaaiz &&
                x.ProviderCustomerId == row.ProviderCustomerId &&
                x.CustomerProfileId != null && x.CustomerProfile != null &&
                x.CustomerProfile.UserId == principalUserId && !x.CustomerProfile.IsDeleted &&
                x.CustomerProfile.CustomerType == CustomerType.Individual &&
                x.CustomerProfile.KycStatus == KycStatus.Approved &&
                x.ProviderStatus != null && x.ProviderStatus.ToUpper() == "VERIFIED", ct))
            throw new InvalidOperationException("The receiving account's individual holder no longer matches the verified primary business owner. Retain the account/deposit for reviewed reconciliation; no automatic reassignment is allowed.");
    }

    public static void ApplyState(WalletDepositAccount row, BlaaizVirtualAccountState state)
    {
        if (row.ProviderAccountId is not null && row.ProviderAccountId != state.Id ||
            state.CustomerId is not null && state.CustomerId != row.ProviderCustomerId ||
            state.WalletId is not null && state.WalletId != row.ProviderWalletId ||
            state.Currency is not null && state.Currency != row.AssetCode)
            throw new InvalidOperationException("The provider account identity does not match its saved owner and wallet.");
        if (row.Status == "Active") return; // stale failures must not erase confirmed bank details
        row.ProviderAccountId = state.Id; row.LastCheckedAt = DateTime.UtcNow; row.LastUpdatedAt = DateTime.UtcNow;
        row.Status = state.Status switch { ProviderAccountMappingStatus.Active => "Active", ProviderAccountMappingStatus.Failed => "Failed", _ => "Pending" };
        row.CanRetryCreation = false;
        row.FailureReason = row.Status == "Failed" ? state.FailureReason ?? "Provider account setup was rejected. Review the customer details with support." : null;
        // Never disclose bank details until the provider explicitly confirms readiness.
        row.AccountNumber = row.Status == "Active" ? state.AccountNumber : null;
        row.AccountName = row.Status == "Active" ? state.AccountName : null;
        row.BankName = row.Status == "Active" ? state.BankName : null;
        row.Iban = row.Status == "Active" ? state.Iban : null;
        row.SortCode = row.Status == "Active" ? state.SortCode : null;
        row.RoutingNumber = row.Status == "Active" ? state.RoutingNumber : null;
        row.ProviderReference = state.Reference;
    }

    public async Task<bool> TryProcessAccountEventAsync(string eventType, string raw, CancellationToken ct)
    {
        var state = BlaaizVirtualAccountState.ParseWebhook(raw, eventType);
        var row = await db.WalletDepositAccounts.SingleOrDefaultAsync(x => x.Environment == channels.EnvironmentName &&
            x.ConnectionKey == wallets.ConnectionKey && !x.IsDeleted && x.ProviderWalletId == state.WalletId &&
            x.ProviderCustomerId == state.CustomerId && x.AssetCode == state.Currency, ct);
        if (row is null) return false;
        await SaveStateAndNotifyAsync(row, state, ct); return true;
    }

    // Called by signature-verified webhooks, or authenticated recovery of a retained
    // signed receipt. Exact account ID is required; email/name never establishes ownership.
    public Task<bool> TryProcessDepositAsync(EmbeddedInboundCollectionRequest request, CancellationToken ct) =>
        TryProcessDepositAsync(request, null, ct);

    // Recovery only contributes receipt validation/audit inside the existing money
    // transaction. It cannot replace provider verification or the collection credit guard.
    internal async Task<bool> TryProcessDepositAsync(EmbeddedInboundCollectionRequest request,
        BankDepositRecoveryCallbacks? recovery, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderAccountId) || string.IsNullOrWhiteSpace(request.ProviderTransactionId)) return false;
        var row = await db.WalletDepositAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Environment == channels.EnvironmentName &&
            x.ConnectionKey == wallets.ConnectionKey && x.ProviderAccountId == request.ProviderAccountId && !x.IsDeleted, ct);
        if (row is null) return false;
        if (!string.IsNullOrWhiteSpace(request.ProviderCustomerId) && request.ProviderCustomerId != row.ProviderCustomerId)
            throw new InvalidOperationException("The deposit customer does not match the receiving account.");
        if (!string.IsNullOrWhiteSpace(request.AccountNumber) && row.AccountNumber is not null && request.AccountNumber != row.AccountNumber)
            throw new InvalidOperationException("The deposit account number does not match the receiving account.");
        if (request.ProviderStatus.ToUpperInvariant() is not ("SUCCESSFUL" or "COMPLETED")) return true;
        if (row.Status != "Active") throw new InvalidOperationException("The receiving account is not ready; retain the webhook for review/retry.");
        var verified = await provider.GetTransactionAsync(request.ProviderTransactionId, ct: ct);
        ValidateVerifiedDeposit(row, request, verified);
        // The financial update and provider receipt commit atomically. Separate
        // transaction-ID and wallet locks protect both replay and concurrent deposits.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var key = ProviderCollectionCreditGuard.LockKey(wallets.ConnectionKey, request.ProviderTransactionId);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
            row = await db.WalletDepositAccounts.FromSqlInterpolated($"SELECT * FROM \"WalletDepositAccounts\" WHERE \"Id\" = {row.Id} FOR UPDATE").SingleAsync(ct);
            await db.Entry(row).ReloadAsync(ct);
            if (row.IsDeleted || row.Status != "Active" || row.Environment != channels.EnvironmentName ||
                row.ConnectionKey != wallets.ConnectionKey || row.ProviderAccountId != request.ProviderAccountId)
                throw new InvalidOperationException("The receiving account or provider connection changed; review the retained deposit again.");
            ValidateVerifiedDeposit(row, request, verified);
            var account = await db.FinancialAccounts.FromSqlInterpolated($"SELECT * FROM \"FinancialAccounts\" WHERE \"Id\" = {row.FinancialAccountId} FOR UPDATE").SingleAsync(ct);
            // Reload an already tracked entity; the SQL row lock alone does not refresh EF's identity map.
            await db.Entry(account).ReloadAsync(ct);
            if (account.IsDeleted || account.Status != FinancialAccountStatus.Active || account.AssetCode != row.AssetCode ||
                account.AccountType != FinancialAccountType.Customer || account.OwnerType is not (FinancialAccountOwnerType.User or FinancialAccountOwnerType.Business))
                throw new InvalidOperationException("Receiving wallet is unavailable. Deposit retained for reconciliation; no balance was changed.");
            var ownerApproved = account.OwnerType == FinancialAccountOwnerType.User
                ? await db.CustomerProfiles.AsNoTracking().AnyAsync(x => x.UserId == account.OwnerId && !x.IsDeleted && x.KycStatus == KycStatus.Approved, ct)
                : await db.BusinessProfiles.AsNoTracking().AnyAsync(x => x.Id == account.OwnerId && !x.IsDeleted && x.KybStatus == KybStatus.Approved, ct);
            if (!ownerApproved) throw new InvalidOperationException("Receiving owner requires compliance review. The webhook is retained; no balance was changed.");
            if (account.OwnerType == FinancialAccountOwnerType.Business &&
                await db.PaymentChannels.AsNoTracking().AnyAsync(x => x.Id == row.PaymentChannelId &&
                    x.CapabilityCode == BlaaizChannelCapabilities.BusinessPrincipalVirtualAccount, ct))
                await EnsureBusinessPrincipalMappingCurrentAsync(row, account.OwnerId, ct);
            if (recovery is not null) await recovery.ValidateAndStart(row, account, verified, ct);
            var existing = await db.ProviderTransactions.AsNoTracking().SingleOrDefaultAsync(x => x.ProviderCode == ProviderCode.Blaaiz && x.ProviderTransactionId == request.ProviderTransactionId, ct);
            if (existing?.CollectionId is not null)
            {
                var replay = await db.Collections.AsNoTracking().SingleAsync(x => x.Id == existing.CollectionId, ct);
                if (replay.FinancialAccountId != row.FinancialAccountId || replay.Amount != verified.Amount || replay.CurrencyCode != row.AssetCode ||
                    replay.RelatedEntityType != nameof(WalletDepositAccount) || replay.RelatedEntityId != row.Id)
                    throw new InvalidOperationException("The provider transaction already belongs to a different collection.");
                if (recovery is not null)
                {
                    await recovery.Complete(replay, true, ct);
                    await db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct); return true;
            }
            if (existing is not null) throw new InvalidOperationException("Provider transaction exists without a completed wallet deposit; reconciliation is required.");
            var channelName = await db.PaymentChannels.AsNoTracking().Where(x => x.Id == row.PaymentChannelId).Select(x => x.DisplayName).SingleAsync(ct);
            var collection = new Collection { Purpose = PaymentOperationPurpose.AccountFunding,
                FinancialAccountId = account.Id, RelatedEntityType = nameof(WalletDepositAccount), RelatedEntityId = row.Id,
                ContextEntityType = nameof(FinancialAccount), ContextEntityId = account.Id,
                Reference = $"COL-VA-{Guid.NewGuid():N}", CurrencyCode = row.AssetCode, Amount = verified.Amount,
                PaymentMethod = PaymentMethod.VirtualAccount, PaymentChannelId = row.PaymentChannelId, PaymentChannelName = channelName,
                Status = CollectionStatus.Successful, ProviderCode = "BLAAIZ", ProviderCollectionId = request.ProviderTransactionId,
                ProviderReference = verified.ProviderReference, InitiatedAt = DateTime.UtcNow, ConfirmedAt = DateTime.UtcNow };
            db.Collections.Add(collection);
            await new ProviderCollectionCreditGuard(db, wallets, api).PrepareAsync(collection, request.ProviderTransactionId, ct);
            await credits.ApplySuccessfulCollectionAsync(collection, null, "VerifiedBankDeposit", ct);
            db.ProviderTransactions.Add(new ProviderTransaction { ProviderCode = ProviderCode.Blaaiz,
                ProviderTransactionId = request.ProviderTransactionId, CollectionId = collection.Id, Collection = collection,
                ProviderReference = verified.ProviderReference, TransactionType = "collection", ProviderStatus = verified.ProviderStatus,
                CurrencyCode = row.AssetCode, Amount = verified.Amount, AmountWithoutFee = request.AmountWithoutFee,
                ProviderFeeAmount = request.ProviderFeeAmount, ProviderFeeCurrencyCode = request.ProviderFeeCurrencyCode,
                RawPayloadJson = verified.RawResponseJson, LastSyncedAt = DateTime.UtcNow });
            if (recovery is not null) await recovery.Complete(collection, false, ct);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            // The outer webhook handler will save its FAILED receipt. Do not allow
            // that SaveChanges to accidentally persist our rolled-back tracked money.
            await ProviderCollectionCreditGuard.RestoreMoneyTrackingAsync(db);
            throw;
        }
    }

    public static void ValidateVerifiedDeposit(WalletDepositAccount account, EmbeddedInboundCollectionRequest request, RemittanceTransactionStatusResult verified)
    {
        if (verified.ProviderTransactionId != request.ProviderTransactionId ||
            verified.TransactionType.ToLowerInvariant() != "collection" ||
            verified.ProviderStatus.ToUpperInvariant() is not ("SUCCESSFUL" or "COMPLETED") ||
            verified.CurrencyCode.ToUpperInvariant() != account.AssetCode || request.CurrencyCode.ToUpperInvariant() != account.AssetCode ||
            request.Amount <= 0 || verified.Amount != request.Amount)
            throw new InvalidOperationException("Provider transaction verification did not match the deposit identity, amount, currency and successful status.");
        // Validate account/customer/wallet identifiers when the verification response includes them.
        using var document = JsonDocument.Parse(verified.RawResponseJson);
        var data = document.RootElement.TryGetProperty("data", out var d) ? d : document.RootElement;
        foreach (var pair in new[] { ("customer_id", account.ProviderCustomerId), ("wallet_id", account.ProviderWalletId),
                     ("business_wallet_id", account.ProviderWalletId), ("virtual_account_id", account.ProviderAccountId), ("virtual_bank_account_id", account.ProviderAccountId) })
            if (data.TryGetProperty(pair.Item1, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() != pair.Item2)
                throw new InvalidOperationException("Verified provider transaction identifies a different receiving account.");
        // The provider can return the receiving identity as a nested object. This
        // is deliberately separate from source_information (the sender's bank).
        if (data.TryGetProperty("virtual_bank_account", out var bank) && bank.ValueKind != JsonValueKind.Null)
        {
            if (bank.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Verified provider transaction contains invalid receiving-account details.");
            foreach (var pair in new[] { ("id", account.ProviderAccountId), ("account_number", account.AccountNumber) })
            {
                if (!bank.TryGetProperty(pair.Item1, out var value)) continue;
                // IBAN-only accounts can explicitly omit the optional number.
                if (pair.Item1 == "account_number" && value.ValueKind == JsonValueKind.Null) continue;
                if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) ||
                    value.GetString() != pair.Item2)
                    throw new InvalidOperationException("Verified provider transaction identifies a different receiving account.");
            }
        }
    }

    public static WalletDepositAccountDto ToDto(WalletDepositAccount row, Guid? requestedChannel = null)
    {
        var ready = row.Status == "Active"; var fields = new List<FundingInstructionFieldDto>();
        void Add(string key, string label, string? value) { if (ready && !string.IsNullOrWhiteSpace(value)) fields.Add(new(key, label, value)); }
        Add("bank_name", "Bank", row.BankName); Add("account_name", "Account name", row.AccountName);
        Add("account_number", "Account number", row.AccountNumber); Add("iban", "IBAN", row.Iban);
        Add("sort_code", "Sort code", row.SortCode); Add("routing_number", "Routing number", row.RoutingNumber);
        // Never label a local collection ID or provider transaction ID as a payment reference.
        return new(row.Id, row.FinancialAccountId, requestedChannel ?? row.PaymentChannelId, row.AssetCode, row.Status,
            row.CanRetryCreation, row.FailureReason, new("BankAccount", row.AssetCode, "Your deposit bank details",
                ready ? "Use only these verified details and send the account currency. Your balance updates after a confirmed deposit, not after account creation."
                    : row.FailureReason ?? "The bank account is not ready. Check status; do not send funds until verified details appear.",
                ready, fields, ready ? ["Send the account currency from an eligible bank account.", "Wait for the provider to confirm the deposit, then refresh your wallet.", "Contact support with the deposit reference if a confirmed payment is missing."] : []));
    }
    private static string Clean(string value, int max) => value.Length <= max ? value : value[..max];
}

internal sealed record BankDepositRecoveryCallbacks(
    Func<WalletDepositAccount, FinancialAccount, RemittanceTransactionStatusResult, CancellationToken, Task> ValidateAndStart,
    Func<Collection, bool, CancellationToken, Task> Complete);
