using KorridorX.Services.Recipients;
using KorridorX.Services.BusinessBeneficiaries;
using KorridorX.Models.BusinessBeneficiaries;
using KorridorX.Providers.Remittance.Blaaiz;
using System.Data;
using KorridorX.Services.PaymentChannels;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Dtos.Payments;
using KorridorX.Exceptions;
using KorridorX.Extensions;
using KorridorX.Infrastructure;
using KorridorX.Models.Enums;
using KorridorX.Models.Payments;
using KorridorX.Models.Providers;
using KorridorX.Models.Recipients;
using KorridorX.Models.Transfers;
using KorridorX.Providers.Remittance;
using KorridorX.Services.Compliance;
using KorridorX.Services.BusinessFunding;
using KorridorX.Services.References;
using KorridorX.Services.Transfers;
using KorridorX.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using KorridorX.Services.Providers;
using KorridorX.Services.Treasury;
using KorridorX.Services.FinancialCore;

namespace KorridorX.Services.Payments;

public class PayoutService : IPayoutService
{
    private readonly AppDbContext _db;
    private readonly IReferenceGenerator _referenceGenerator;
    private readonly IPayoutStatusService _payoutStatusService;
    private readonly IRemittanceProvider _remittanceProvider;
    private readonly IComplianceGateService _complianceGateService;
    private readonly ITransferStatusService _transferStatusService;
    private readonly IBusinessFundingService _businessFundingService;
    private readonly ITransferRiskService _transferRiskService;
    private readonly IComplianceScreeningService _screeningService;
    private readonly IOutboundFundsRestrictionService _outboundFundsRestrictions;
    private readonly IProviderWalletResolver _wallets;
    private readonly PaymentChannelService _channels;
    private readonly IProviderPayoutLiquidityService _liquidity;
    private readonly ILogger<PayoutService> _logger;
    private readonly IComplianceDailyLimitService _dailyLimits;
    private readonly HouseSendDispatchRouter? _houseRouting;
    private readonly IFinancialReservationService? _houseReservations;
    private string _dispatchStage = "idle";

    public PayoutService(AppDbContext db, IReferenceGenerator referenceGenerator,
        IPayoutStatusService payoutStatusService, IRemittanceProvider remittanceProvider,
        IComplianceGateService complianceGateService, ITransferStatusService transferStatusService,
        IBusinessFundingService businessFundingService, ITransferRiskService transferRiskService,
        IComplianceScreeningService screeningService, IOutboundFundsRestrictionService outboundFundsRestrictions,
        IProviderWalletResolver wallets, PaymentChannelService channels, IProviderPayoutLiquidityService liquidity,
        ILogger<PayoutService>? logger = null)
        : this(db, referenceGenerator, payoutStatusService, remittanceProvider, complianceGateService,
            transferStatusService, businessFundingService, transferRiskService, screeningService,
            outboundFundsRestrictions, wallets, channels, liquidity, DisabledDailyLimitService.Instance, logger) { }

    public PayoutService(
        AppDbContext db,
        IReferenceGenerator referenceGenerator,
        IPayoutStatusService payoutStatusService,
        IRemittanceProvider remittanceProvider,
        IComplianceGateService complianceGateService,
        ITransferStatusService transferStatusService,
        IBusinessFundingService businessFundingService,
        ITransferRiskService transferRiskService,
        IComplianceScreeningService screeningService,
        IOutboundFundsRestrictionService outboundFundsRestrictions,
        IProviderWalletResolver wallets, PaymentChannelService channels,
        IProviderPayoutLiquidityService liquidity,
        IComplianceDailyLimitService dailyLimits,
        ILogger<PayoutService>? logger = null,
        HouseSendDispatchRouter? houseRouting = null,
        IFinancialReservationService? houseReservations = null)
    {
        _db = db;
        _referenceGenerator = referenceGenerator;
        _payoutStatusService = payoutStatusService;
        _remittanceProvider = remittanceProvider;
        _complianceGateService = complianceGateService;
        _transferStatusService = transferStatusService;
        _businessFundingService = businessFundingService;
        _transferRiskService = transferRiskService;
        _screeningService = screeningService;
        _outboundFundsRestrictions = outboundFundsRestrictions;
        _wallets = wallets; _channels = channels; _liquidity = liquidity;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PayoutService>.Instance;
        _dailyLimits = dailyLimits ?? throw new ArgumentNullException(nameof(dailyLimits));
        _houseRouting = houseRouting;
        _houseReservations = houseReservations;
    }

    public async Task<PayoutDetailsDto> DispatchForTransferAsync(
        Guid transferId,
        string source,
        Guid? changedByUserId = null,
        CancellationToken ct = default)
    {
        _dispatchStage = "load_transfer";
        var transfer = await _db.Transfers
            .Include(x => x.CustomerProfile)
            .Include(x => x.BusinessProfile)
            .Include(x => x.Recipient)
            .Include(x => x.RecipientBankAccount)
            .Include(x => x.RecipientMobileWallet)
            .Include(x => x.BusinessBeneficiary)
            .Include(x => x.BusinessBeneficiaryBankAccount)
            .Include(x => x.BusinessBeneficiaryMobileWallet)
            .FirstOrDefaultAsync(x => x.Id == transferId && !x.IsDeleted, ct);

        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }

        _dispatchStage = "load_payout_history";
        var payout = await _db.Payouts
            .Include(x => x.Transfer)
            .ThenInclude(x => x!.CustomerProfile)
            .Include(x => x.Attempts)
            .FirstOrDefaultAsync(x => x.TransferId == transferId && !x.IsDeleted, ct);

        if (payout is not null && payout.Status is PayoutStatus.Initiated or PayoutStatus.Processing or PayoutStatus.Successful)
        {
            return ToDetailsDto(payout);
        }

        if (payout is not null && payout.Attempts.Count > 0 &&
            !await HasUnusedRetryReceiptAsync(transfer.Id, ct) &&
            !(!_dailyLimits.IsEnabled && payout.Attempts.All(x => x.ComplianceDailyLimitReservationId is null) &&
                string.Equals(source, "AdminRetry", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "A payout attempt already exists. Verify its outcome before authorizing any recovery.");
        }

        if (transfer.Status is not TransferStatus.PaymentReceived and not TransferStatus.Processing)
        {
            throw new InvalidOperationException(
                $"Payout cannot be dispatched while the transfer status is '{transfer.Status}'.");
        }

        if (transfer.IsOperationalHold)
        {
            throw new InvalidOperationException(
                $"Transfer payout is blocked by an operational hold: {transfer.OperationalHoldReason ?? "support review required"}.");
        }

        _dispatchStage = "risk_check";
        _transferRiskService.EnsureCanProceedToPayout(transfer);
        _dispatchStage = "screening_check";
        await _screeningService.EnsureTransferCanProceedToPayoutAsync(transfer, ct);
        _dispatchStage = "outbound_restrictions";
        await EnsureTransferOutboundRestrictionAsync(transfer, ct);

        _dispatchStage = "recipient_destination";
        var destination = await ResolveDestinationAsync(transfer, changedByUserId, ct);
        if (destination.IsMobileWallet)
        {
            throw new InvalidOperationException($"Mobile-wallet payouts are not yet enabled for {_remittanceProvider.ProviderName}.");
        }

        var preferredMethod = destination.ConsumerBankAccount is not null
            ? RecipientPayoutPolicy.Method(destination.ConsumerBankAccount)
            : destination.BusinessBankAccount is not null
                ? BusinessBeneficiaryPayoutPolicy.Method(destination.BusinessBankAccount)
                : transfer.BusinessProfileId.HasValue &&
                  string.Equals(transfer.DestinationCurrencyCode, "CAD", StringComparison.OrdinalIgnoreCase)
                    ? PaymentMethod.Interac
                    : (PaymentMethod?)null;
        if (payout is not null && preferredMethod.HasValue && payout.PaymentMethod != preferredMethod.Value)
            throw new InvalidOperationException("The saved payout method no longer matches the recipient account.");
        _dispatchStage = "payment_channel";
        var channel = await _channels.ResolvePayoutAsync(transfer, payout, ct, preferredMethod);
        var paymentMethod = payout?.PaymentMethod ?? channel?.Capability.PaymentMethod ?? preferredMethod ?? ResolvePayoutMethod(transfer.DestinationCurrencyCode);
        _dispatchStage = "recipient_details";
        var foreignBank = BlaaizCurrencyRequirements.IsForeignBank(transfer.DestinationCurrencyCode);
        if (foreignBank)
        {
            if (destination.ConsumerBankAccount is { } consumerBank)
            {
                if (!consumerBank.IsActive || consumerBank.IsDeleted || RecipientPayoutPolicy.Method(consumerBank) != paymentMethod)
                    throw new InvalidOperationException("An active recipient account matching the selected payout method is required.");
                RecipientPayoutPolicy.Validate(consumerBank);
            }
            else if (destination.BusinessBankAccount is { } businessBank)
            {
                if (BusinessBeneficiaryPayoutPolicy.Method(businessBank) != paymentMethod ||
                    !BusinessBeneficiaryPayoutPolicy.IsReady(businessBank))
                    throw new InvalidOperationException("The business bank account no longer has complete payout routing details.");
            }
            else
            {
                throw new InvalidOperationException("Complete recipient bank routing details are required for this payout.");
            }
        }
        else
        {
            if (paymentMethod == PaymentMethod.Interac && transfer.BusinessProfileId.HasValue)
            {
                PayoutDestinationCapabilityPolicy.EnsureBusinessInteracSupported(
                    _remittanceProvider.ProviderCode.ToString(), transfer.DestinationCurrencyCode);
                BusinessBeneficiaryInteracPolicy.Validate(transfer.BusinessBeneficiary
                    ?? throw new InvalidOperationException("Business Interac beneficiary is missing."));
            }
            else if (paymentMethod == PaymentMethod.BankTransfer && transfer.BusinessProfileId.HasValue &&
                destination.BusinessBankAccount is { } businessBank &&
                !BusinessBeneficiaryPayoutPolicy.IsReady(businessBank))
            {
                throw new InvalidOperationException("The business bank account no longer meets payout routing requirements.");
            }
            ValidateDestination(
                transfer.DestinationCurrencyCode,
                paymentMethod,
                destination.BankAccountIsActive,
                destination.BankAccountIsDeleted,
                destination.ProviderBankId,
                destination.AccountNumber,
                destination.Email);
        }

        _dispatchStage = "provider_customer_compliance";
        var compliance = transfer.BusinessProfileId.HasValue
            ? await _complianceGateService.EnsureBusinessCanInitiateMoneyMovementAsync(
                transfer.BusinessProfileId.Value,
                _remittanceProvider.ProviderCode,
                ct)
            : await _complianceGateService.EnsureCanInitiateMoneyMovementAsync(
                transfer.CustomerProfileId
                    ?? throw new InvalidOperationException("Transfer customer profile is missing."),
                _remittanceProvider.ProviderCode,
                ct);

        var payoutProviderCustomerId = compliance.ProviderCustomerId;
        if (transfer.BusinessCustomerId.HasValue)
        {
            payoutProviderCustomerId = await _db.ProviderCustomers
                .AsNoTracking()
                .Where(x =>
                    x.ProviderCode == _remittanceProvider.ProviderCode &&
                    x.BusinessCustomerId == transfer.BusinessCustomerId.Value &&
                    !x.IsDeleted)
                .Select(x => x.ProviderCustomerId)
                .SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException(
                    "Embedded business customer has not completed provider onboarding for transfers.");
        }

        _dispatchStage = "persist_payout";
        if (payout is null)
        {
            payout = new Payout
            {
                TransferId = transfer.Id,
                Transfer = transfer,
                Reference = await GenerateUniquePayoutReferenceAsync(ct),
                CurrencyCode = transfer.DestinationCurrencyCode,
                Amount = transfer.DestinationAmount,
                PaymentChannelId = channel?.Channel.Id, PaymentChannelName = channel?.Channel.DisplayName,
                PaymentMethod = paymentMethod,
                Status = PayoutStatus.Pending,
                ProviderCode = transfer.ProviderCode,
                CreatedByUserId = changedByUserId
            };

            if (channel is not null) _channels.Record(channel, "Payout", payout.Id, transfer.DestinationCountryCode,
                transfer.BusinessProfileId.HasValue, transfer.BusinessProfileId ?? transfer.CustomerProfile!.UserId,
                null, payout.Amount);
            _db.Payouts.Add(payout);
            await _db.SaveChangesAsync(ct);
        }

        if (!string.Equals(transfer.ProviderCode, _remittanceProvider.ProviderName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected transfer provider is not the active remittance adapter.");

        // Customer source-currency funding and recipient settlement are distinct.
        // Spend the selected receiving-currency wallet at Blaaiz; the customer's
        // source reservation and agreed conversion remain on the transfer.
        var payoutWalletCurrency = BlaaizCurrencyRequirements.RecipientPayoutWalletCurrency(transfer.DestinationCurrencyCode);
        _dispatchStage = "provider_wallet";
        var walletId = await _wallets.SelectAsync("Payout", payout.Id, _remittanceProvider.ProviderName,
            payoutWalletCurrency, null, ProviderWalletResolver.Payout, payout.Attempts.Count > 0, ct);
        _dispatchStage = "provider_liquidity";
        await _liquidity.EnsureAvailableAsync(transfer.ProviderCode,
            transfer.DestinationCurrencyCode, transfer.DestinationAmount,
            walletId, ct);

        // Optional pilot: policy must explicitly specify one pair, environment,
        // amount cap and cost assumptions. No new house trade on admin retries.
        // Revalidate budget eligibility before any treasury execution; the
        // normal claim still performs its own mandatory check under lock.
        var routingPolicy = _houseRouting?.Policy(transfer, _wallets.EnvironmentName);
        if (_houseRouting is not null && _houseReservations is not null && routingPolicy is not null &&
            routingPolicy.CanStart(transfer, source) && payout.Status == PayoutStatus.Pending && payout.Attempts.Count == 0)
        {
            _dispatchStage = "house_routing_preflight";
            await using (var budget = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
            {
                await _dailyLimits.EnsureReservedAsync(ComplianceDailyLimitOperationType.Transfer, transfer.Id,
                    ComplianceDailyLimitTransferPolicy.Subject(transfer), transfer.SourceCurrencyCode, transfer.SourceAmount, ct);
                await budget.CommitAsync(ct);
            }
            _dispatchStage = "house_routing";
            await _houseRouting.ExecuteAsync(transfer, payout.Id, source, walletId,
                _wallets.EnvironmentName, _wallets.ConnectionKey, ct);
        }
        // Check the same pinned provider wallet again after a fully matched
        // order (including restart/replay with new execution disabled). A balance
        // observation is not a provider reservation. Never authorize the routed
        // branch unless this check was actually completed in this dispatch call.
        var routedLiquidityChecked = false;
        if (routingPolicy is not null && _houseReservations is not null)
        {
            var houseOrderId = HouseSendOrderStagingService.OrderIdForTransfer(transfer.Id);
            if (await _db.TradeOrders.IgnoreQueryFilters().AsNoTracking().AnyAsync(x =>
                x.Id == houseOrderId && !x.IsDeleted && x.Status == TradeOrderStatus.Filled, ct))
            {
                _dispatchStage = "house_routing_provider_liquidity";
                var checkedWallet = await _wallets.SelectAsync("Payout", payout.Id, _remittanceProvider.ProviderName,
                    payoutWalletCurrency, null, ProviderWalletResolver.Payout, payout.Attempts.Count > 0, ct);
                if (checkedWallet != walletId)
                    throw new InvalidOperationException("Linked house trade requires reconciliation before payout dispatch.");
                await _liquidity.EnsureAvailableAsync(transfer.ProviderCode, transfer.DestinationCurrencyCode,
                    transfer.DestinationAmount + routingPolicy.PayoutFeeAllowance, walletId, ct);
                routedLiquidityChecked = true;
            }
        }

        var sanitizedRequest = JsonSerializer.Serialize(new
        {
            providerWalletId = walletId,
            payoutId = payout.Id,
            payoutReference = payout.Reference,
            transferId = transfer.Id,
            transferReference = transfer.Reference,
            transferOwnerType = transfer.BusinessProfileId.HasValue ? "business" : "individual",
            sourceCurrency = transfer.SourceCurrencyCode,
            providerFundingCurrency = payoutWalletCurrency,
            destinationCurrency = transfer.DestinationCurrencyCode,
            amount = transfer.DestinationAmount,
            paymentMethod = paymentMethod.ToString(),
            recipient = new
            {
                destination.FirstName,
                destination.LastName,
                destination.Email,
                bankName = destination.BankName,
                providerBankId = destination.ProviderBankId,
                providerPartyId = destination.ProviderPartyId,
                providerDestinationId = destination.ProviderDestinationId,
                accountNumber = MaskSensitive(destination.AccountNumber)
            }
        });

        var attempt = new PayoutAttempt
        {
            PayoutId = payout.Id,
            Payout = payout,
            Status = ProviderRequestStatus.Pending,
            RequestPayloadJson = sanitizedRequest,
            AttemptedAt = DateTime.UtcNow
        };

        // Before any provider POST, claim processing durably. This conditional
        // update synchronizes with the row lock in consumer cancellation.
        // Another dispatcher or a completed customer cancellation means STOP.
        _dispatchStage = "claim_dispatch";
        var dispatchSubject = ComplianceDailyLimitTransferPolicy.Subject(transfer);
        var dispatchPrincipal = transfer.SourceAmount;
        var dispatchCurrency = transfer.SourceCurrencyCode;
        await using (var claim = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            var capacity = await _dailyLimits.EnsureReservedAsync(ComplianceDailyLimitOperationType.Transfer,
                transfer.Id, dispatchSubject, dispatchCurrency, dispatchPrincipal, ct);
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Transfers\" WHERE \"Id\" = {transfer.Id} FOR UPDATE", ct);
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payout.Id} FOR UPDATE", ct);
            await _db.Entry(transfer).ReloadAsync(ct);
            await _db.Entry(payout).ReloadAsync(ct);
            if (ComplianceDailyLimitTransferPolicy.Subject(transfer) != dispatchSubject ||
                transfer.SourceAmount != dispatchPrincipal || transfer.SourceCurrencyCode != dispatchCurrency)
                throw new InvalidOperationException("The accepted transfer changed before its dispatch claim. Operations must review it.");
            if (payout.Status is PayoutStatus.Initiated or PayoutStatus.Processing or PayoutStatus.Successful)
            {
                await claim.CommitAsync(ct);
                return ToDetailsDto(payout);
            }
            _dispatchStage = "house_routing_fence";
            if (routedLiquidityChecked && routingPolicy is not null && _houseReservations is not null)
                await HouseSendDispatchFence.EnsureRoutedDispatchAllowedAsync(_db, _houseReservations,
                    transfer.Id, payout.Id, walletId, _wallets.EnvironmentName, _wallets.ConnectionKey,
                    routingPolicy.PayoutFeeAllowance, ct);
            else
                await HouseSendDispatchFence.EnsureNormalDispatchAllowedAsync(_db, transfer.Id, payout.Id, ct);
            _dispatchStage = "claim_dispatch";
            attempt.ComplianceDailyLimitReservationId = capacity?.ReservationId;
            var observedStatus = transfer.Status;
            var claimed = await _db.Transfers.Where(x =>
                    x.Id == transfer.Id && x.Status == observedStatus &&
                    !x.IsDeleted && !x.IsComplianceHold && !x.IsOperationalHold &&
                    (x.Status == TransferStatus.PaymentReceived || x.Status == TransferStatus.Processing) &&
                    !_db.PayoutAttempts.Any(a => a.PayoutId == payout.Id &&
                        a.Status == ProviderRequestStatus.Pending))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.Status, TransferStatus.Processing), ct);
            if (claimed != 1)
                throw new InvalidOperationException(
                    "Payout dispatch was superseded or already claimed. No provider payout was submitted.");

            // ExecuteUpdate does not update the tracked entity or its EF
            // concurrency original. Synchronize them before SaveChanges.
            _db.Entry(transfer).Property(x => x.Status).OriginalValue = TransferStatus.Processing;
            if (observedStatus == TransferStatus.PaymentReceived)
                _transferStatusService.ApplyTransition(
                    transfer, TransferStatus.Processing,
                    new TransferStatusTransitionContext(
                        Source: "System",
                        Reason: "Transfer processing started.",
                        ChangedByUserId: changedByUserId,
                        EventType: "TRANSFER_PROCESSING",
                        Title: "Transfer processing",
                        Description: "We are preparing to send your transfer."));

            // A new GUID-keyed child of an existing payout must be explicitly
            // Added. Navigation discovery can otherwise treat it as an existing
            // row and issue UPDATE, failing before the provider request.
            // Persist the INSERT inside the same durable dispatch claim.
            _db.PayoutAttempts.Add(attempt);
            await _db.SaveChangesAsync(ct);
            await claim.CommitAsync(ct);
        }

        RemittancePayoutResult? providerResult = null;
        try
        {
            await EnsureTransferOutboundRestrictionAsync(transfer, ct);

        _dispatchStage = "provider_submission";
            var result = await _remittanceProvider.InitiatePayoutAsync(
                new RemittancePayoutRequest(
                    transfer.Id,
                    payout.Id,
                    paymentMethod,
                    transfer.DestinationAmount,
                    payoutWalletCurrency,
                    payoutWalletCurrency,
                    payoutProviderCustomerId,
                    walletId,
                    destination.FirstName,
                    destination.LastName,
                    destination.Email,
                    destination.PhoneNumber,
                    destination.ProviderBankId,
                    destination.BankName,
                    destination.VerifiedAccountName ?? destination.AccountName,
                    destination.AccountNumber,
                    destination.RoutingNumber,
                    destination.SortCode,
                    destination.Iban,
                    destination.SwiftBic,
                    $"KorridorX transfer {transfer.Reference}",
                    RecipientType: destination.ConsumerBankAccount?.RecipientType ?? destination.BusinessBankAccount?.RecipientType,
                    AccountType: destination.ConsumerBankAccount?.AccountType ?? destination.BusinessBankAccount?.AccountType,
                    RecipientCountry: destination.ConsumerBankAccount?.CountryCode ?? destination.BusinessBankAccount?.CountryCode,
                    RecipientState: destination.ConsumerBankAccount?.State ?? destination.BusinessBankAccount?.State,
                    RecipientStreet: destination.ConsumerBankAccount?.Street ?? destination.BusinessBankAccount?.Street,
                    RecipientCity: destination.ConsumerBankAccount?.City ?? destination.BusinessBankAccount?.City,
                    RecipientPostalCode: destination.ConsumerBankAccount?.PostalCode ?? destination.BusinessBankAccount?.PostalCode,
                    BicCode: destination.ConsumerBankAccount?.SwiftBic ?? destination.BusinessBankAccount?.SwiftBic),
                ct);
            providerResult = result;
            CanonicalPayoutOutcomePolicy.ValidateReturnedTransaction(payout, result);

            await using var settlement = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

            var payoutStatus = MapProviderPayoutStatus(result.ProviderStatus);
            _dispatchStage = "save_provider_result";
            var providerError = BlaaizErrorDetails.Read(result.RawResponseJson,
                $"{_remittanceProvider.ProviderName} rejected the payout.");
            var metadata = JsonSerializer.Serialize(new
            {
                provider = _remittanceProvider.ProviderName,
                providerStatus = result.ProviderStatus,
                providerTransactionId = result.ProviderTransactionId,
                providerReference = result.ProviderReference,
                businessTransfer = transfer.BusinessProfileId.HasValue
            });

            await _payoutStatusService.ApplyTransitionAsync(
                payout,
                payoutStatus,
                new PayoutStatusTransitionContext(
                    Source: source,
                    Reason: payoutStatus == PayoutStatus.Failed
                        ? providerError.Format()
                        : $"Payout submitted to {_remittanceProvider.ProviderName}.",
                    ChangedByUserId: changedByUserId,
                    ProviderPayoutId: result.ProviderTransactionId,
                    ProviderReference: result.ProviderReference,
                    InteracQuestion: result.InteracQuestion,
                    InteracAnswer: result.InteracAnswer,
                    ProviderRequestId: result.ProviderRequestLogId.ToString(),
                    ProviderResponseId: result.ProviderTransactionId,
                    RequestPayloadJson: sanitizedRequest,
                    ResponsePayloadJson: result.RawResponseJson,
                    MetadataJson: metadata,
                    OccurredAt: result.ProviderCreatedAt,
                    IsAuthoritativeProviderOutcome: true),
                attempt, ct);

            await UpsertProviderTransactionAsync(
                payout,
                result.ProviderTransactionId,
                result.ProviderReference,
                result.ProviderStatus,
                result.CurrencyCode,
                result.Amount,
                result.RawResponseJson,
                result.ProviderCreatedAt,
                ct);

            if (string.Equals(payout.ProviderPayoutId, result.ProviderTransactionId, StringComparison.Ordinal))
            {
                transfer.ProviderTransferId = result.ProviderTransactionId;
                transfer.ProviderReference = result.ProviderReference;
                transfer.LastUpdatedAt = DateTime.UtcNow;
            }

            await _db.SaveChangesAsync(ct);
            await settlement.CommitAsync(ct);
            return ToDetailsDto(payout);
        }
        catch (Exception ex)
        {
            // A timeout, cancellation, malformed success or local save failure after the durable
            // claim proves no non-execution. Keep the wallet and daily receipt held; never auto-resend.
            try { await RecordUnknownOutcomeAsync(payout.Id, attempt.Id, ex as ProviderIntegrationException,
                providerResult, changedByUserId, CancellationToken.None); }
            catch { _logger.LogWarning("An unconfirmed payout outcome remains protected by its durable submission claim. PayoutId={PayoutId}.", payout.Id); }
            throw;
        }
    }

    private async Task RecordUnknownOutcomeAsync(Guid payoutId, Guid attemptId, ProviderIntegrationException? error,
        RemittancePayoutResult? observedResult, Guid? actorId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var payout = await _db.Payouts.Include(x => x.Transfer).Include(x => x.Attempts)
            .SingleAsync(x => x.Id == payoutId, ct);
        if (payout.TransferId is { } transferId)
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Transfers\" WHERE \"Id\" = {transferId} FOR UPDATE", ct);
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE", ct);
        await _db.Entry(payout).ReloadAsync(ct);
        var attempt = payout.Attempts.Single(x => x.Id == attemptId);
        await _db.Entry(attempt).ReloadAsync(ct);
        // A concurrent authoritative webhook may already have settled this exact attempt.
        if (attempt.Status != ProviderRequestStatus.Pending)
        {
            await transaction.CommitAsync(ct);
            return;
        }
        attempt.ErrorMessage = "The provider submission outcome is unconfirmed. Reconciliation is required before retry or release.";
        attempt.ProviderRequestId = error?.RequestLogId?.ToString() ?? attempt.ProviderRequestId;
        if (observedResult is not null && !string.IsNullOrWhiteSpace(observedResult.ProviderTransactionId))
        {
            attempt.ProviderResponseId = observedResult.ProviderTransactionId;
            var latest = payout.Attempts.OrderByDescending(x => x.AttemptedAt).ThenByDescending(x => x.Id).First();
            if (latest.Id == attempt.Id && string.IsNullOrWhiteSpace(payout.ProviderPayoutId))
            {
                payout.ProviderPayoutId = observedResult.ProviderTransactionId;
                payout.ProviderReference = observedResult.ProviderReference;
            }
            await UpsertProviderTransactionAsync(payout, observedResult.ProviderTransactionId,
                observedResult.ProviderReference, observedResult.ProviderStatus, observedResult.CurrencyCode,
                observedResult.Amount, observedResult.RawResponseJson, observedResult.ProviderCreatedAt, ct);
        }
        if (payout.Transfer is not null)
        {
            await _db.Entry(payout.Transfer).ReloadAsync(ct);
            if (!payout.Transfer.IsOperationalHold)
            {
                payout.Transfer.IsOperationalHold = true;
                payout.Transfer.OperationalHoldReason = CanonicalPayoutOutcomePolicy.UnknownHoldReason;
            }
        }
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<PayoutDetailsDto> RetryFailedAsync(
        Guid payoutId,
        Guid changedByUserId,
        CancellationToken ct = default)
    {
        var initial = await _db.Payouts.AsNoTracking()
            .Include(x => x.Transfer)
            .Include(x => x.Attempts)
            .FirstOrDefaultAsync(x => x.Id == payoutId && !x.IsDeleted, ct);

        if (initial is null)
        {
            throw new InvalidOperationException("Payout not found.");
        }

        if (initial.Status != PayoutStatus.Failed)
        {
            throw new InvalidOperationException("Only a failed payout can be retried.");
        }

        var initialTransfer = initial.Transfer
            ?? throw new InvalidOperationException("Remittance payout is missing its transfer.");

        var initialAttempt = initial.Attempts.OrderByDescending(x => x.AttemptedAt).ThenByDescending(x => x.Id).FirstOrDefault();
        var previousReceipt = initialAttempt?.ComplianceDailyLimitReservationId;
        ComplianceDailyLimitPreparation? preparation = null;
        if (previousReceipt is { } releasedId)
        {
            if (string.IsNullOrWhiteSpace(initialAttempt?.ProviderResponseId))
                throw new InvalidOperationException("The prior payout has no confirmed provider transaction. Operations must reconcile it before retry.");
            preparation = await _dailyLimits.PrepareRetryAsync(ComplianceDailyLimitTransferPolicy.Subject(initialTransfer),
                ComplianceDailyLimitOperationType.Transfer, initialTransfer.Id, releasedId,
                initialTransfer.SourceCurrencyCode, initialTransfer.SourceAmount, ct);
            if (preparation is null)
                throw new InvalidOperationException("A budgeted payout retry requires an active reviewed daily-capacity policy.");
        }
        else if (_dailyLimits.IsEnabled)
            throw new InvalidOperationException("The prior payout has no reviewed daily-capacity receipt. Operations must review it before retry.");

        await using (var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            var capacity = await _dailyLimits.ReserveAsync(preparation, changedByUserId, ct);
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Transfers\" WHERE \"Id\" = {initialTransfer.Id} FOR UPDATE", ct);
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE", ct);
            var payout = await _db.Payouts.Include(x => x.Transfer).Include(x => x.Attempts)
                .SingleAsync(x => x.Id == payoutId && !x.IsDeleted, ct);
            var transfer = payout.Transfer ?? throw new InvalidOperationException("Remittance payout is missing its transfer.");
            var currentAttempt = payout.Attempts.OrderByDescending(x => x.AttemptedAt).ThenByDescending(x => x.Id).FirstOrDefault();
            if (payout.Status != PayoutStatus.Failed || transfer.Id != initialTransfer.Id || currentAttempt?.Id != initialAttempt?.Id)
                throw new InvalidOperationException("The payout changed while its retry was being prepared. Refresh its status.");
            ComplianceDailyLimitTransferPolicy.ValidatePreparation(preparation, transfer);

            if (transfer.Status != TransferStatus.RefundPending)
            {
                throw new InvalidOperationException(
                    $"Payout retry requires the transfer to be in RefundPending, but it is '{transfer.Status}'.");
            }

            if (transfer.IsOperationalHold)
            {
                throw new InvalidOperationException(
                    $"Payout retry is blocked by an operational hold: {transfer.OperationalHoldReason ?? "support review required"}.");
            }

            await _businessFundingService.ReactivateTransferReservationAsync(
                transfer,
                changedByUserId,
                "AdminRetry",
                ct);

            _transferStatusService.ApplyTransition(
                transfer,
                TransferStatus.Processing,
                new TransferStatusTransitionContext(
                    Source: "Admin",
                    Reason: "An operations user approved a retry of the failed recipient payout.",
                    ChangedByUserId: changedByUserId,
                    EventType: "PAYOUT_RETRY_APPROVED",
                    Title: "Payout retry started",
                    Description: "The failed recipient payout is being retried."));

            payout.ProviderPayoutId = null;
            payout.ProviderReference = null;
            payout.FailureReason = null;
            payout.FailedAt = null;
            if (capacity is not null) payout.Status = PayoutStatus.Pending;
            payout.LastUpdatedAt = DateTime.UtcNow;
            payout.LastUpdatedByUserId = changedByUserId;
            transfer.ProviderTransferId = null;
            transfer.ProviderReference = null;

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        return await DispatchForTransferAsync(
            initialTransfer.Id,
            "AdminRetry",
            changedByUserId,
            ct);
    }

    public async Task<int> DispatchPendingAsync(int batchSize, CancellationToken ct = default)
    {
        batchSize = Math.Clamp(batchSize, 1, 500);

        var transfers = await PayoutDispatchQueue.Unsubmitted(
                _db.Transfers.AsNoTracking(), _db.Payouts.IgnoreQueryFilters(), _db.PayoutAttempts.IgnoreQueryFilters(), _db.ComplianceDailyLimitReservations.IgnoreQueryFilters())
            .Where(x => !x.IsComplianceHold && !x.IsOperationalHold)
            .OrderBy(x => x.PaymentReceivedAt ?? x.CreatedAt)
            .ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.Reference })
            .Take(batchSize)
            .ToListAsync(ct);

        var dispatched = 0;
        foreach (var transfer in transfers)
        {
            try
            {
                await DispatchForTransferAsync(transfer.Id, "System", null, ct);
                dispatched++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Preflight can fail before an attempt exists. Do not silently
                // lose that failure, or log raw bank details/provider bodies.
                var code = ex switch
                {
                    InvalidOperationException when ex.Message.StartsWith(
                        "Provider payout-wallet liquidity is insufficient.", StringComparison.Ordinal)
                        => "PROVIDER_LIQUIDITY_INSUFFICIENT",
                    InvalidOperationException when ex.Message.StartsWith(
                        "A verified, active provider payout wallet is required", StringComparison.Ordinal)
                        => "PROVIDER_WALLET_NOT_READY",
                    InvalidOperationException when ex.Message.StartsWith(
                        "Linked house trade requires reconciliation", StringComparison.Ordinal)
                        => "HOUSE_TRADE_RECONCILIATION_REQUIRED",
                    ProviderIntegrationException => "PROVIDER_REQUEST_FAILED",
                    DbUpdateException => "PAYOUT_STORAGE_FAILED",
                    _ => "PAYOUT_PRECHECK_OR_PROCESSING_FAILED"
                };
                var providerFailure = ex as ProviderIntegrationException;
                var message = BlaaizErrorDetails.Safe(ex.Message);
                _logger.LogWarning(
                    "KX-PAYOUT-005: Transfer {TransferReference} ({TransferId}) blocked. Stage={FailureStage}; ReasonCode={ReasonCode}; Error={ErrorMessage}; ExceptionType={ExceptionType}; ProviderHttpStatus={ProviderHttpStatus}; ProviderRequestLogId={ProviderRequestLogId}; ProviderErrorCode={ProviderErrorCode}; ProviderRequestReference={ProviderRequestReference}.",
                    transfer.Reference, transfer.Id, _dispatchStage, code, message, ex.GetType().Name,
                    providerFailure?.ProviderStatusCode, providerFailure?.RequestLogId,
                    providerFailure?.ProviderErrorCode, providerFailure?.ProviderRequestReference);
                // Discard unsaved mutations from the failed operation before
                // persisting a diagnostic in the existing timeline table.
                _db.ChangeTracker.Clear();
                try
                {
                    await PayoutFailureRecorder.RecordAsync(_db, transfer.Id,
                        _dispatchStage, code, message, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception recordingError)
                {
                    _logger.LogWarning(
                        "KX-PAYOUT-005: Could not persist diagnostic for transfer {TransferReference}; ExceptionType={ExceptionType}.",
                        transfer.Reference, recordingError.GetType().Name);
                }
            }
            finally
            {
                // This batch owns its scoped context. A failed transfer must
                // not leave tracked mutations to be saved by the next one.
                _db.ChangeTracker.Clear();
            }
        }

        return dispatched;
    }

    private Task<bool> HasUnusedRetryReceiptAsync(Guid transferId, CancellationToken ct) =>
        _db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking().AnyAsync(receipt =>
            !receipt.IsDeleted && receipt.OperationType == ComplianceDailyLimitOperationType.Transfer && receipt.OperationId == transferId &&
            receipt.Status == ComplianceDailyLimitReservationStatus.Reserved &&
            !_db.PayoutAttempts.IgnoreQueryFilters().Any(attempt => attempt.Payout.TransferId == transferId && attempt.Status == ProviderRequestStatus.Pending) &&
            !_db.PayoutAttempts.IgnoreQueryFilters().Any(attempt => attempt.ComplianceDailyLimitReservationId == receipt.Id), ct);

    public async Task<PayoutDetailsDto> GetPayoutByIdAsync(
        Guid userId,
        Guid payoutId,
        CancellationToken ct = default)
    {
        var payout = await BuildOwnedPayoutQuery(userId)
            .FirstOrDefaultAsync(x => x.Id == payoutId, ct);

        if (payout is null)
        {
            throw new InvalidOperationException("Payout not found.");
        }

        return ToDetailsDto(payout);
    }

    public async Task<PayoutDetailsDto> GetTransferPayoutAsync(
        Guid userId,
        Guid transferId,
        CancellationToken ct = default)
    {
        var payout = await BuildOwnedPayoutQuery(userId)
            .FirstOrDefaultAsync(x => x.TransferId == transferId, ct);

        if (payout is null)
        {
            throw new InvalidOperationException("No payout has been created for this transfer.");
        }

        return ToDetailsDto(payout);
    }

    public async Task<PagedResult<PayoutDto>> GetMyPayoutsAsync(
        Guid userId,
        int page,
        int pageSize,
        CancellationToken ct = default)
    {
        var paged = await _db.Payouts
            .AsNoTracking()
            .Include(x => x.Transfer)
            .Where(x =>
                x.Purpose == PaymentOperationPurpose.Remittance &&
                x.TransferId != null &&
                x.Transfer != null &&
                x.Transfer.CustomerProfileId != null &&
                x.Transfer.CustomerProfile!.UserId == userId &&
                !x.IsDeleted &&
                !x.Transfer.IsDeleted &&
                !x.Transfer.CustomerProfile!.IsDeleted)
            .OrderByDescending(x => x.CreatedAt)
            .PaginateAsync(page, pageSize, ct);

        return new PagedResult<PayoutDto>
        {
            Items = paged.Items.Select(ToDto).ToList(),
            Meta = paged.Meta
        };
    }

    private IQueryable<Payout> BuildOwnedPayoutQuery(Guid userId) =>
        _db.Payouts
            .AsNoTracking()
            .Include(x => x.Transfer)
            .ThenInclude(x => x!.CustomerProfile)
            .Include(x => x.Attempts)
            .Where(x =>
                x.Purpose == PaymentOperationPurpose.Remittance &&
                x.TransferId != null &&
                x.Transfer != null &&
                x.Transfer.CustomerProfileId != null &&
                x.Transfer.CustomerProfile!.UserId == userId &&
                !x.IsDeleted &&
                !x.Transfer.IsDeleted &&
                !x.Transfer.CustomerProfile!.IsDeleted);

    private async Task UpsertProviderTransactionAsync(
        Payout payout,
        string providerTransactionId,
        string? providerReference,
        string providerStatus,
        string currencyCode,
        decimal amount,
        string rawPayload,
        DateTime? providerCreatedAt,
        CancellationToken ct)
    {
        var transaction = await _db.ProviderTransactions
            .FirstOrDefaultAsync(x =>
                x.ProviderCode == _remittanceProvider.ProviderCode &&
                x.ProviderTransactionId == providerTransactionId,
                ct);

        if (transaction is null)
        {
            transaction = new ProviderTransaction
            {
                ProviderCode = _remittanceProvider.ProviderCode,
                TransferId = payout.TransferId,
                PayoutId = payout.Id,
                ProviderTransactionId = providerTransactionId,
                TransactionType = "payout"
            };
            _db.ProviderTransactions.Add(transaction);
        }

        transaction.TransferId = payout.TransferId;
        transaction.PayoutId = payout.Id;
        transaction.ProviderReference = providerReference;
        transaction.ProviderStatus = providerStatus;
        transaction.CurrencyCode = currencyCode;
        transaction.Amount = amount;
        transaction.RawPayloadJson = rawPayload;
        transaction.ProviderCreatedAt = providerCreatedAt;
        transaction.LastSyncedAt = DateTime.UtcNow;
        transaction.LastUpdatedAt = DateTime.UtcNow;
    }

    private async Task<string> GenerateUniquePayoutReferenceAsync(CancellationToken ct)
    {
        for (var i = 0; i < 5; i++)
        {
            var reference = _referenceGenerator.GeneratePayoutReference();
            if (!await _db.Payouts.AsNoTracking().AnyAsync(x => x.Reference == reference, ct))
            {
                return reference;
            }
        }

        throw new InvalidOperationException("Unable to generate a unique payout reference.");
    }

    private static PaymentMethod ResolvePayoutMethod(string destinationCurrencyCode) =>
        BlaaizCurrencyRequirements.Require(destinationCurrencyCode).PaymentMethod;

    private async Task EnsureTransferOutboundRestrictionAsync(
        Transfer transfer,
        CancellationToken ct)
    {
        if (transfer.BusinessCustomerId.HasValue)
        {
            await _outboundFundsRestrictions
                .EnsureBusinessCustomerOutboundAllowedAsync(
                    transfer.BusinessCustomerId.Value,
                    "transfer_payout_dispatch",
                    ct);
            return;
        }

        if (transfer.BusinessProfileId.HasValue)
        {
            await _outboundFundsRestrictions
                .EnsureBusinessOutboundAllowedAsync(
                    transfer.BusinessProfileId.Value,
                    "transfer_payout_dispatch",
                    ct);
            return;
        }

        var userId = transfer.CustomerProfile?.UserId
            ?? throw new InvalidOperationException(
                "Transfer customer user is missing.");

        await _outboundFundsRestrictions
            .EnsureUserOutboundAllowedAsync(
                userId,
                "transfer_payout_dispatch",
                ct);
    }

    private async Task<PayoutDestination> ResolveDestinationAsync(
        Transfer transfer,
        Guid? changedByUserId,
        CancellationToken ct)
    {
        if (transfer.BusinessProfileId.HasValue)
        {
            var beneficiary = transfer.BusinessBeneficiary
                ?? throw new InvalidOperationException("Business transfer beneficiary is missing.");

            var names = SplitName(beneficiary.Name);
            var firstName = string.IsNullOrWhiteSpace(beneficiary.ContactFirstName)
                ? names.FirstName
                : beneficiary.ContactFirstName.Trim();
            var lastName = string.IsNullOrWhiteSpace(beneficiary.ContactLastName)
                ? names.LastName
                : beneficiary.ContactLastName.Trim();

            var account = transfer.BusinessBeneficiaryBankAccount;
            var wallet = transfer.BusinessBeneficiaryMobileWallet;

            var providerView = account is null
                ? null
                : await ResolveBankProviderViewAsync(
                    PayoutDestinationType.BusinessBeneficiaryBankAccount,
                    account.Id,
                    account.ProviderBankId,
                    account.ProviderBeneficiaryId,
                    account.ProviderBankAccountId,
                    account.IsVerified,
                    account.ProviderVerifiedAccountName,
                    account.ProviderVerificationReference,
                    account.VerificationAttemptedAt,
                    account.VerifiedAt,
                    account.LastVerificationError,
                    changedByUserId,
                    ct);

            if (providerView is { IsActive: false })
                throw new InvalidOperationException("The beneficiary payout provider mapping is inactive.");

            return new PayoutDestination(
                firstName,
                lastName,
                beneficiary.Email,
                beneficiary.PhoneNumber,
                account?.BankName,
                providerView?.ProviderBankId ?? account?.ProviderBankId,
                (providerView is { IsVerified: true } ? providerView.ProviderVerifiedAccountName : null) ??
                    (account?.IsVerified == true ? account.ProviderVerifiedAccountName : null),
                account?.AccountName,
                account?.AccountNumber,
                account?.RoutingNumber,
                account?.SortCode,
                account?.Iban,
                account?.SwiftBic,
                account?.IsActive ?? false,
                account?.IsDeleted ?? false,
                providerView is not null
                ? providerView.IsActive && providerView.IsVerified
                : account?.IsVerified ?? false,
                wallet is not null,
                providerView?.ProviderPartyId ?? account?.ProviderBeneficiaryId,
                providerView?.ProviderDestinationId ?? account?.ProviderBankAccountId,
                null,
                account);
        }

        var recipient = transfer.Recipient
            ?? throw new InvalidOperationException("Transfer recipient is missing.");

        var recipientAccount = transfer.RecipientBankAccount;

        var recipientProviderView = recipientAccount is null
            ? null
            : await ResolveBankProviderViewAsync(
                PayoutDestinationType.RecipientBankAccount,
                recipientAccount.Id,
                recipientAccount.ProviderBankId,
                recipientAccount.ProviderRecipientId,
                recipientAccount.ProviderBankAccountId,
                recipientAccount.IsVerified,
                recipientAccount.ProviderVerifiedAccountName,
                recipientAccount.ProviderVerificationReference,
                recipientAccount.VerificationAttemptedAt,
                recipientAccount.VerifiedAt,
                recipientAccount.LastVerificationError,
                changedByUserId,
                ct);

        return new PayoutDestination(
            recipient.FirstName,
            recipient.LastName,
            recipient.Email,
            recipient.PhoneNumber,
            recipientAccount?.BankName,
            recipientProviderView?.ProviderBankId ?? recipientAccount?.ProviderBankId,
            recipientProviderView?.ProviderVerifiedAccountName ?? recipientAccount?.ProviderVerifiedAccountName,
            recipientAccount?.AccountName,
            recipientAccount?.AccountNumber,
            recipientAccount?.RoutingNumber,
            recipientAccount?.SortCode,
            recipientAccount?.Iban,
            recipientAccount?.SwiftBic,
            recipientAccount?.IsActive ?? false,
            recipientAccount?.IsDeleted ?? false,
            recipientProviderView is not null
                ? recipientProviderView.IsActive && recipientProviderView.IsVerified
                : recipientAccount?.IsVerified ?? false,
            transfer.RecipientMobileWallet is not null,
            recipientProviderView?.ProviderPartyId ?? recipientAccount?.ProviderRecipientId,
            recipientProviderView?.ProviderDestinationId ?? recipientAccount?.ProviderBankAccountId,
            recipientAccount);
    }

    private async Task<PayoutDestinationProviderMapping?> ResolveBankProviderViewAsync(
        PayoutDestinationType destinationType,
        Guid destinationId,
        string? legacyProviderBankId,
        string? legacyProviderPartyId,
        string? legacyProviderDestinationId,
        bool legacyIsVerified,
        string? legacyVerifiedAccountName,
        string? legacyVerificationReference,
        DateTime? legacyVerificationAttemptedAt,
        DateTime? legacyVerifiedAt,
        string? legacyVerificationError,
        Guid? changedByUserId,
        CancellationToken ct)
    {
        var providerCode = _remittanceProvider.ProviderCode;

        var mapping = await _db.PayoutDestinationProviderMappings
            .FirstOrDefaultAsync(x =>
                x.DestinationType == destinationType &&
                x.DestinationId == destinationId &&
                x.ProviderCode == providerCode &&
                !x.IsDeleted,
                ct);

        var hasLegacyProviderState =
            !string.IsNullOrWhiteSpace(legacyProviderBankId) ||
            !string.IsNullOrWhiteSpace(legacyProviderPartyId) ||
            !string.IsNullOrWhiteSpace(legacyProviderDestinationId) ||
            legacyIsVerified ||
            !string.IsNullOrWhiteSpace(legacyVerifiedAccountName) ||
            !string.IsNullOrWhiteSpace(legacyVerificationReference);

        if (mapping is null)
        {
            if (!hasLegacyProviderState)
            {
                return null;
            }

            mapping = new PayoutDestinationProviderMapping
            {
                DestinationType = destinationType,
                DestinationId = destinationId,
                ProviderCode = providerCode,
                ProviderBankId = legacyProviderBankId,
                ProviderPartyId = legacyProviderPartyId,
                ProviderDestinationId = legacyProviderDestinationId,
                IsVerified = legacyIsVerified,
                VerificationAttemptedAt = legacyVerificationAttemptedAt,
                VerifiedAt = legacyVerifiedAt,
                ProviderVerifiedAccountName = legacyVerifiedAccountName,
                ProviderVerificationReference = legacyVerificationReference,
                LastVerificationError = legacyVerificationError,
                IsActive = true,
                CreatedByUserId = changedByUserId
            };

            _db.PayoutDestinationProviderMappings.Add(mapping);
            await _db.SaveChangesAsync(ct);
            return mapping;
        }

        var changed = false;

        if (string.IsNullOrWhiteSpace(mapping.ProviderBankId) &&
            !string.IsNullOrWhiteSpace(legacyProviderBankId))
        {
            mapping.ProviderBankId = legacyProviderBankId;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(mapping.ProviderPartyId) &&
            !string.IsNullOrWhiteSpace(legacyProviderPartyId))
        {
            mapping.ProviderPartyId = legacyProviderPartyId;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(mapping.ProviderDestinationId) &&
            !string.IsNullOrWhiteSpace(legacyProviderDestinationId))
        {
            mapping.ProviderDestinationId = legacyProviderDestinationId;
            changed = true;
        }

        if (changed)
        {
            mapping.LastUpdatedAt = DateTime.UtcNow;
            mapping.LastUpdatedByUserId = changedByUserId;
            await _db.SaveChangesAsync(ct);
        }

        return mapping;
    }

    private static void ValidateDestination(
        string currencyCode,
        PaymentMethod method,
        bool bankAccountIsActive,
        bool bankAccountIsDeleted,
        string? providerBankId,
        string? accountNumber,
        string? recipientEmail)
    {
        if (method == PaymentMethod.BankTransfer)
        {
            if (!bankAccountIsActive || bankAccountIsDeleted)
            {
                throw new InvalidOperationException("An active recipient bank account is required for payout.");
            }

            if (string.IsNullOrWhiteSpace(providerBankId) || string.IsNullOrWhiteSpace(accountNumber))
            {
                throw new InvalidOperationException(
                    $"A provider bank selection and account number are required for {currencyCode} payout.");
            }

            if (currencyCode == "NGN" && (accountNumber.Length != 10 ||
                accountNumber.Any(ch => ch is < '0' or > '9')))
                throw new InvalidOperationException("NGN payout requires a valid ten-digit bank account number.");

            // A provider account-name lookup is advisory. NGN routing still requires
            // a selected provider bank and correctly shaped account number; the
            // downstream provider may accept or reject the attempted payment.
        }

        if (method == PaymentMethod.Interac && string.IsNullOrWhiteSpace(recipientEmail))
        {
            throw new InvalidOperationException("Recipient email is required for an Interac payout.");
        }
    }

    private static (string FirstName, string LastName) SplitName(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return ("Business", "Beneficiary");
        if (parts.Length == 1) return (parts[0], "Beneficiary");
        return (parts[0], string.Join(' ', parts.Skip(1)));
    }

    private sealed record PayoutDestination(
        string FirstName,
        string LastName,
        string? Email,
        string? PhoneNumber,
        string? BankName,
        string? ProviderBankId,
        string? VerifiedAccountName,
        string? AccountName,
        string? AccountNumber,
        string? RoutingNumber,
        string? SortCode,
        string? Iban,
        string? SwiftBic,
        bool BankAccountIsActive,
        bool BankAccountIsDeleted,
        bool BankAccountIsVerified,
        bool IsMobileWallet,
        string? ProviderPartyId,
        string? ProviderDestinationId,
        RecipientBankAccount? ConsumerBankAccount = null,
        BusinessBeneficiaryBankAccount? BusinessBankAccount = null);

    private static PayoutStatus MapProviderPayoutStatus(string status) =>
        status.Trim().ToUpperInvariant() switch
        {
            "SUCCESSFUL" or "COMPLETED" => PayoutStatus.Successful,
            "PROCESSING" => PayoutStatus.Processing,
            "FAILED" or "REJECTED" => PayoutStatus.Failed,
            "REVERSED" => PayoutStatus.Reversed,
            _ => PayoutStatus.Initiated
        };

    private static PayoutDetailsDto ToDetailsDto(Payout payout) =>
        new(
            ToDto(payout),
            payout.Attempts
                .OrderByDescending(x => x.AttemptedAt)
                .Select(x => new PayoutAttemptDto(
                    x.Id,
                    x.PayoutId,
                    x.Status,
                    x.ProviderRequestId,
                    x.ProviderResponseId,
                    x.RequestPayloadJson,
                    x.ResponsePayloadJson,
                    x.AttemptedAt,
                    x.ErrorMessage))
                .ToList());

    private static PayoutDto ToDto(Payout payout) =>
        new(
            payout.Id,
            payout.TransferId,
            payout.Purpose,
            payout.FinancialAccountId,
            payout.RelatedEntityType,
            payout.RelatedEntityId,
            payout.ContextEntityType,
            payout.ContextEntityId,
            payout.Transfer?.Reference,
            payout.Transfer?.Status,
            payout.Reference,
            payout.CurrencyCode,
            payout.Amount,
            payout.PaymentMethod,
            payout.Status,
            payout.ProviderCode,
            payout.ProviderPayoutId,
            payout.ProviderReference,
            payout.InteracQuestion,
            payout.InteracAnswer,
            payout.InitiatedAt,
            payout.CompletedAt,
            payout.FailedAt,
            payout.ReversedAt,
            payout.FailureReason,
            payout.CreatedAt,
            payout.LastUpdatedAt);

    private static string? MaskSensitive(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= 4 ? "****" : $"***{value[^4..]}";
    }
}
