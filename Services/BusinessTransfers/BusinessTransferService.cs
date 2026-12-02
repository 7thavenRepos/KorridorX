using System.Data;
using KorridorX.Data;
using KorridorX.Dtos.BusinessTransfers;
using KorridorX.Dtos.Fx;
using KorridorX.Dtos.Transfers;
using KorridorX.Extensions;
using KorridorX.Infrastructure;
using KorridorX.Models.BusinessBeneficiaries;
using KorridorX.Models.BusinessTransfers;
using KorridorX.Models.Enums;
using KorridorX.Models.Fx;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Providers;
using KorridorX.Models.Transfers;
using KorridorX.Providers.Remittance;
using KorridorX.Services.BusinessBeneficiaries;
using KorridorX.Services.References;
using KorridorX.Services.BusinessFunding;
using KorridorX.Services.Notifications;
using KorridorX.Services.Payments;
using KorridorX.Services.Transfers;
using KorridorX.Services.Compliance;
using KorridorX.Services.Security;
using KorridorX.Services.Fx;
using KorridorX.Services.FinancialCore;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.BusinessTransfers;

public class BusinessTransferService : IBusinessTransferService
{
    private readonly AppDbContext _db;
    private readonly IComplianceDailyLimitService _dailyLimits;
    private readonly IComplianceGateService _complianceGate;
    private readonly IBusinessAccessService _accessService;
    private readonly IReferenceGenerator _referenceGenerator;
    private readonly ITransferStatusService _transferStatusService;
    private readonly IBusinessFundingService _fundingService;
    private readonly INotificationQueueService _notifications;
    private readonly IComplianceLimitService _complianceLimitService;
    private readonly ITransferRiskService _transferRiskService;
    private readonly IComplianceScreeningService _screeningService;
    private readonly ITransactionMonitoringService _transactionMonitoringService;
    private readonly IOutboundFundsRestrictionService _outboundFundsRestrictions;
    private readonly ILiveFxRateService _liveRates;
    private readonly IRemittanceProvider _remittanceProvider;
    private readonly IFinancialReservationService _reservations;

    public BusinessTransferService(
        AppDbContext db,
        IBusinessAccessService accessService,
        IReferenceGenerator referenceGenerator,
        ITransferStatusService transferStatusService,
        IBusinessFundingService fundingService,
        INotificationQueueService notifications,
        IComplianceLimitService complianceLimitService,
        ITransferRiskService transferRiskService,
        IComplianceScreeningService screeningService,
        ITransactionMonitoringService transactionMonitoringService,
        IOutboundFundsRestrictionService outboundFundsRestrictions,
        ILiveFxRateService liveRates,
        IRemittanceProvider remittanceProvider,
        IFinancialReservationService reservations)
        : this(db, accessService, referenceGenerator, transferStatusService, fundingService, notifications, complianceLimitService, transferRiskService, screeningService, transactionMonitoringService, outboundFundsRestrictions, liveRates, remittanceProvider, reservations, DisabledDailyLimitService.Instance, new ComplianceGateService(db))
    {
    }

    public BusinessTransferService(
        AppDbContext db,
        IBusinessAccessService accessService,
        IReferenceGenerator referenceGenerator,
        ITransferStatusService transferStatusService,
        IBusinessFundingService fundingService,
        INotificationQueueService notifications,
        IComplianceLimitService complianceLimitService,
        ITransferRiskService transferRiskService,
        IComplianceScreeningService screeningService,
        ITransactionMonitoringService transactionMonitoringService,
        IOutboundFundsRestrictionService outboundFundsRestrictions,
        ILiveFxRateService liveRates,
        IRemittanceProvider remittanceProvider,
        IFinancialReservationService reservations,
        IComplianceDailyLimitService dailyLimits,
        IComplianceGateService complianceGate)
    {
        _db = db;
        _dailyLimits = dailyLimits ?? throw new ArgumentNullException(nameof(dailyLimits));
        _complianceGate = complianceGate ?? throw new ArgumentNullException(nameof(complianceGate));
        _accessService = accessService;
        _referenceGenerator = referenceGenerator;
        _transferStatusService = transferStatusService;
        _fundingService = fundingService;
        _notifications = notifications;
        _complianceLimitService = complianceLimitService;
        _transferRiskService = transferRiskService;
        _screeningService = screeningService;
        _transactionMonitoringService = transactionMonitoringService;
        _outboundFundsRestrictions = outboundFundsRestrictions;
        _liveRates = liveRates;
        _remittanceProvider = remittanceProvider;
        _reservations = reservations;
    }

    /// <summary>
    /// Read-only discovery for the quote form. It never includes unrelated
    /// business records or recipients lacking a ready bank destination in the
    /// chosen receiving currency and an enabled payout country.
    /// </summary>
    public async Task<BusinessQuoteDestinationOptionsDto> GetQuoteDestinationOptionsAsync(
        Guid userId, string destinationCurrencyCode, TransferType transferType, CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(
            userId, BusinessPermission.CreateTransfers, ct);
        // Recipient discovery also requires explicit permission to view business beneficiaries.
        await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ViewBeneficiaries, ct);
        if (transferType is not TransferType.BusinessToConsumer and not TransferType.BusinessToBusiness)
            throw new InvalidOperationException("Choose Business to individual or Business to business.");

        var currency = NormalizeAssetCode(destinationCurrencyCode);
        var receivingCountries = await _db.CountryAssets.AsNoTracking()
            .Where(x => x.AssetCode == currency &&
                x.Country.IsSupported && x.Country.IsReceiveCountry &&
                x.Asset.IsSupported && x.Asset.BusinessEnabled && x.CanReceive)
            .Select(x => x.CountryCode).Distinct().ToArrayAsync(ct);
        var expectedType = transferType == TransferType.BusinessToBusiness
            ? BusinessBeneficiaryType.Business : BusinessBeneficiaryType.Individual;

        var eligible = await _db.BusinessBeneficiaries.AsNoTracking()
            .Where(BusinessTransferRecipientEligibilityPolicy.ForQuote(
                access.BusinessProfileId, expectedType, currency, receivingCountries))
            .Include(x => x.BankAccounts)
            .OrderBy(x => x.Name).ThenBy(x => x.Id)
            .ToListAsync(ct);

        var ready = eligible
            .Where(x => BusinessTransferRecipientEligibilityPolicy.HasReadyDestination(x, currency))
            .Select(x => new BusinessQuoteRecipientOptionDto(
                x.Id, x.Name, x.CountryCode, x.BeneficiaryType))
            .ToList();

        return new BusinessQuoteDestinationOptionsDto(
            receivingCountries.Length, receivingCountries.Length > 1, ready);
    }

    public async Task<TransferQuoteDto> CreateQuoteAsync(
        Guid userId,
        CreateBusinessTransferQuoteRequestDto request,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(
            userId,
            BusinessPermission.CreateTransfers,
            ct);

        if (request.TransferType is not TransferType.BusinessToConsumer and not TransferType.BusinessToBusiness)
        {
            throw new InvalidOperationException("Business quotes must be BusinessToConsumer or BusinessToBusiness.");
        }

        if (request.SourceAmount <= 0)
        {
            throw new InvalidOperationException("Source amount must be greater than zero.");
        }

        var sourceCurrency = NormalizeAssetCode(request.SourceCurrencyCode);
        var destinationCurrency = NormalizeAssetCode(request.DestinationCurrencyCode);

        var business = await _db.BusinessProfiles
            .AsNoTracking()
            .FirstAsync(x => x.Id == access.BusinessProfileId && !x.IsDeleted, ct);

        // Currency-only quotes derive both countries from authoritative master data.
        // Legacy explicit-country clients still follow their existing validations.
        var sourceCountry = string.IsNullOrWhiteSpace(request.SourceCountryCode)
            ? await ResolveQuoteSourceCountryAsync(business.CountryCode, business.OperatingCountryCode, sourceCurrency, ct)
            : NormalizeCountryCode(request.SourceCountryCode);
        var destinationCountry = string.IsNullOrWhiteSpace(request.DestinationCountryCode)
            ? await ResolveQuoteDestinationCountryAsync(access.BusinessProfileId, request.BusinessBeneficiaryId,
                destinationCurrency, request.TransferType, ct)
            : NormalizeCountryCode(request.DestinationCountryCode);

        if (!string.Equals(business.CountryCode, sourceCountry, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(business.OperatingCountryCode, sourceCountry, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The source country must match the business registered or operating country.");
        }

        await EnsureCorridorAsync(sourceCountry, sourceCurrency, true, ct);
        await EnsureCorridorAsync(destinationCountry, destinationCurrency, false, ct);

        var fee = await GetFeeAsync(
            sourceCurrency,
            destinationCurrency,
            request.TransferType,
            request.SourceAmount,
            ct);

        return await _liveRates.UseFreshRateAsync(
            sourceCurrency, destinationCurrency, FxRateUse.PrefundedBusinessRemittance,
            async (rate, observationId, quoteCt) =>
            {
                var feeAmount = Math.Round(
                    fee.FixedFee + (request.SourceAmount * fee.PercentageFee / 100m),
                    2,
                    MidpointRounding.AwayFromZero);

                var quote = new TransferQuote
                {
                    BusinessProfileId = access.BusinessProfileId,
                    SourceCountryCode = sourceCountry,
                    DestinationCountryCode = destinationCountry,
                    SourceCurrencyCode = sourceCurrency,
                    DestinationCurrencyCode = destinationCurrency,
                    TransferType = request.TransferType,
                    SourceAmount = request.SourceAmount,
                    DestinationAmount = Math.Round(request.SourceAmount * rate.CustomerRate, 2, MidpointRounding.AwayFromZero),
                    ProviderRate = rate.ProviderRate,
                    CustomerRate = rate.CustomerRate,
                    FxRateObservationId = observationId,
                    FeeAmount = feeAmount,
                    FeeCurrencyCode = fee.FeeCurrencyCode,
                    TotalPayableAmount = request.SourceAmount + feeAmount,
                    ProviderCode = _remittanceProvider.ProviderCode.ToString(),
                    ExpiresAt = DateTime.UtcNow.AddMinutes(30),
                    CreatedByUserId = userId
                };

                _db.TransferQuotes.Add(quote);
                await _db.SaveChangesAsync(quoteCt);
                return ToQuoteDto(quote);
            }, ct);
    }

    public async Task<TransferQuoteDto> GetQuoteAsync(
        Guid userId,
        Guid quoteId,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ViewTransfers, ct);
        var quote = await _db.TransferQuotes
            .AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.Id == quoteId &&
                x.BusinessProfileId == access.BusinessProfileId &&
                !x.IsDeleted,
                ct)
            ?? throw new InvalidOperationException("Business transfer quote not found.");

        return ToQuoteDto(quote);
    }

    public async Task<BusinessTransferDetailsDto> CreateTransferAsync(
        Guid userId,
        CreateBusinessTransferRequestDto request,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.CreateTransfers, ct);

        await _outboundFundsRestrictions.EnsureBusinessOutboundAllowedAsync(
            access.BusinessProfileId,
            "business_transfer_create",
            ct);

        if (!Enum.IsDefined(typeof(TransferPurpose), request.Purpose))
            throw new InvalidOperationException("A valid transfer purpose is required.");
        if (!Enum.IsDefined(typeof(BusinessFundingSource), request.FundingSource))
            throw new InvalidOperationException("A valid business funding source is required.");

        // Reference valuation performs any provider FX work before this acceptance
        // transaction. Ownership and principal are revalidated from the quote below.
        var valuationQuote = await _db.TransferQuotes.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == request.TransferQuoteId && x.BusinessProfileId == access.BusinessProfileId && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Business transfer quote not found.");
        ValidateQuote(valuationQuote);
        var operationId = Guid.NewGuid();
        var dailyPreparation = await _dailyLimits.PrepareAsync(BusinessDailySubject(access.BusinessProfileId),
            ComplianceDailyLimitOperationType.Transfer, operationId, valuationQuote.SourceCurrencyCode,
            valuationQuote.SourceAmount, ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        var quote = await _db.TransferQuotes
            .FirstOrDefaultAsync(x =>
                x.Id == request.TransferQuoteId &&
                x.BusinessProfileId == access.BusinessProfileId &&
                !x.IsDeleted,
                ct)
            ?? throw new InvalidOperationException("Business transfer quote not found.");

        ValidateQuote(quote);
        if (quote.SourceAmount != valuationQuote.SourceAmount ||
            !string.Equals(quote.SourceCurrencyCode, valuationQuote.SourceCurrencyCode, StringComparison.Ordinal))
            throw new InvalidOperationException("The transfer quote changed. Create a new quote before sending.");

        var interacEmail = quote.DestinationCurrencyCode == "CAD";
        if (interacEmail)
        {
            if (request.BusinessBeneficiaryBankAccountId.HasValue || request.BusinessBeneficiaryMobileWalletId.HasValue)
                throw new InvalidOperationException("CAD Interac requires beneficiary email, not a bank or mobile-wallet destination.");
            PayoutDestinationCapabilityPolicy.EnsureBusinessInteracSupported(quote.ProviderCode, quote.DestinationCurrencyCode);
        }
        else
        {
            ValidateDestinationSelection(request.BusinessBeneficiaryBankAccountId, request.BusinessBeneficiaryMobileWalletId);
        }

        var enabledAssetCount = await _db.Assets.AsNoTracking()
            .CountAsync(x => x.IsSupported && x.BusinessEnabled &&
                (x.Code == quote.SourceCurrencyCode || x.Code == quote.DestinationCurrencyCode), ct);
        if (enabledAssetCount != (quote.SourceCurrencyCode == quote.DestinationCurrencyCode ? 1 : 2))
            throw new InvalidOperationException("One or more quoted assets are no longer available to business users.");

        if (!interacEmail)
        {
            PayoutDestinationCapabilityPolicy.EnsureSupported(
                quote.ProviderCode,
                request.BusinessBeneficiaryMobileWalletId.HasValue
                    ? PayoutDestinationType.BusinessBeneficiaryMobileWallet
                    : PayoutDestinationType.BusinessBeneficiaryBankAccount);
        }

        var beneficiary = await _db.BusinessBeneficiaries
            .Include(x => x.BankAccounts)
            .Include(x => x.MobileWallets)
            .FirstOrDefaultAsync(x =>
                x.Id == request.BusinessBeneficiaryId &&
                x.BusinessProfileId == access.BusinessProfileId &&
                x.IsActive &&
                !x.IsDeleted,
                ct)
            ?? throw new InvalidOperationException("Business beneficiary not found.");

        ValidateBeneficiaryType(beneficiary.BeneficiaryType, quote.TransferType);
        var bankAccount = request.BusinessBeneficiaryBankAccountId.HasValue
            ? beneficiary.BankAccounts.FirstOrDefault(x =>
                x.Id == request.BusinessBeneficiaryBankAccountId.Value &&
                x.IsActive &&
                !x.IsDeleted)
            : null;
        var mobileWallet = request.BusinessBeneficiaryMobileWalletId.HasValue
            ? beneficiary.MobileWallets.FirstOrDefault(x =>
                x.Id == request.BusinessBeneficiaryMobileWalletId.Value &&
                x.IsActive &&
                !x.IsDeleted)
            : null;

        if (!interacEmail && bankAccount is null && mobileWallet is null)
            throw new InvalidOperationException("The selected beneficiary payout destination is unavailable or inactive.");

        await ValidateDestinationAsync(beneficiary, quote, bankAccount, mobileWallet, ct);

        var approvalRequired = RequiresApproval(access, quote.TotalPayableAmount);
        if (approvalRequired)
        {
            await EnsureApprovalCapacityAsync(
                access,
                userId,
                BusinessPermission.ApproveTransfers,
                ct);
        }

        var transfer = new Transfer
        {
            Id = operationId,
            Reference = await GenerateUniqueReferenceAsync(ct),
            BusinessProfileId = access.BusinessProfileId,
            BusinessBeneficiaryId = beneficiary.Id,
            BusinessBeneficiaryBankAccountId = bankAccount?.Id,
            BusinessBeneficiaryMobileWalletId = mobileWallet?.Id,
            TransferQuoteId = quote.Id,
            TransferType = quote.TransferType,
            Purpose = request.Purpose,
            PurposeNote = Clean(request.PurposeNote, 500),
            SourceCountryCode = quote.SourceCountryCode,
            DestinationCountryCode = quote.DestinationCountryCode,
            SourceCurrencyCode = quote.SourceCurrencyCode,
            DestinationCurrencyCode = quote.DestinationCurrencyCode,
            SourceAmount = quote.SourceAmount,
            DestinationAmount = quote.DestinationAmount,
            FeeAmount = quote.FeeAmount,
            FeeCurrencyCode = quote.FeeCurrencyCode,
            TotalPayableAmount = quote.TotalPayableAmount,
            CustomerRate = quote.CustomerRate,
            ProviderRate = quote.ProviderRate,
            ProviderCode = quote.ProviderCode,
            BusinessFundingSource = request.FundingSource,
            ApprovalStatus = approvalRequired ? BusinessApprovalStatus.Pending : BusinessApprovalStatus.NotRequired,
            RequiredApprovals = approvalRequired ? access.RequiredTransferApprovals : 0,
            RequestedByUserId = userId,
            SubmittedForApprovalAt = approvalRequired ? DateTime.UtcNow : null,
            CreatedByUserId = userId,
            Status = TransferStatus.Draft
        };

        await EnsureBusinessAcceptanceAsync(access.BusinessProfileId, ct);
        await _complianceLimitService.EnsureWithinLimitsAsync(transfer, ct);
        await _dailyLimits.ReserveAsync(dailyPreparation, userId, ct);

        _db.Transfers.Add(transfer);

        _transferStatusService.ApplyTransition(
            transfer,
            approvalRequired
                ? TransferStatus.PendingApproval
                : TransferStatus.PendingPayment,
            new TransferStatusTransitionContext(
                Source: "Business",
                Reason: approvalRequired
                    ? "Business transfer submitted for approval."
                    : "Business transfer is approved and waiting for funding confirmation.",
                ChangedByUserId: userId,
                EventType: approvalRequired ? "BUSINESS_TRANSFER_PENDING_APPROVAL" : "BUSINESS_TRANSFER_CREATED",
                Title: approvalRequired ? "Approval required" : "Business transfer created",
                Description: approvalRequired
                    ? "The transfer is waiting for the required business approvals."
                    : "The business transfer has been created successfully."));

        await _transferRiskService.AssessAsync(transfer, userId, ct);
        await _screeningService.ScreenTransferAsync(transfer, userId, ct);
        await _transactionMonitoringService.MonitorAsync(transfer, userId, ct);

        quote.IsUsed = true;
        quote.UsedAt = DateTime.UtcNow;
        quote.LastUpdatedAt = DateTime.UtcNow;
        quote.LastUpdatedByUserId = userId;

        if (approvalRequired)
        {
            await _notifications.QueueBusinessAsync(
                access.BusinessProfileId,
                "Business transfer approval required",
                $"Transfer {transfer.Reference} requires {transfer.RequiredApprovals} approval(s).",
                "Transfer",
                transfer.Id,
                ct);
        }
        else
        {
            await _fundingService.PrepareApprovedTransferFundingAsync(
                transfer,
                userId,
                "BusinessTransfer",
                ct);
        }

        try
        {
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(ct);
            throw new InvalidOperationException(
                "The business transfer quote was consumed while this transfer was being created. Please create a new quote.");
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();

            var quoteAlreadyConsumed = await _db.Transfers
                .AsNoTracking()
                .AnyAsync(x =>
                    x.TransferQuoteId == quote.Id &&
                    !x.IsDeleted,
                    ct);

            if (quoteAlreadyConsumed)
            {
                throw new InvalidOperationException(
                    "The business transfer quote has already been used to create a transfer. Please create a new quote.");
            }

            throw;
        }

        return await GetTransferAsync(userId, transfer.Id, ct);
    }

    public async Task<BusinessTransferDetailsDto> GetTransferAsync(
        Guid userId,
        Guid transferId,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ViewTransfers, ct);
        var transfer = await BusinessTransferQuery(access.BusinessProfileId)
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == transferId, ct)
            ?? throw new InvalidOperationException("Business transfer not found.");

        var canCancel = access.HasPermission(BusinessPermission.CreateTransfers) &&
            (await GetCancellationStateAsync(transfer, tracking: false, ct)).CanCancel;
        return await ToDetailsDtoAsync(transfer, canCancel, ct);
    }

    public async Task<TransferReceiptDto> GetReceiptAsync(
        Guid userId, Guid transferId, CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ViewTransfers, ct);
        var transfer = await BusinessTransferQuery(access.BusinessProfileId)
            .AsNoTracking()
            .Include(x => x.BusinessProfile)
            .FirstOrDefaultAsync(x => x.Id == transferId, ct)
            ?? throw new InvalidOperationException("Business transfer not found.");
        return BusinessTransferReceiptBuilder.Build(transfer);
    }

    public async Task<BusinessTransferDetailsDto> CancelAsync(
        Guid userId, Guid transferId, CancelTransferRequestDto request, CancellationToken ct = default)
    {
        // Check both permissions before any transaction or mutation, including
        // retries. The returned details must be readable by the same actor.
        var access = await _accessService.EnsurePermissionAsync(
            userId, BusinessPermission.CreateTransfers | BusinessPermission.ViewTransfers, ct);
        var reason = string.IsNullOrWhiteSpace(request.Reason)
            ? "Cancelled by an authorized business user before processing."
            : request.Reason.Trim();
        if (reason.Length > 1000)
            throw new InvalidOperationException("Cancellation reason must be 1000 characters or fewer.");

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            // Payout dispatch claims Processing by updating this same row before
            // any provider POST. Whichever transaction wins makes the other stop.
            var transfer = await LockBusinessTransferAsync(access.BusinessProfileId, transferId, ct);

            if (transfer.Status != TransferStatus.Cancelled)
            {
                var state = await GetCancellationStateAsync(transfer, tracking: true, ct);
                if (!state.CanCancel)
                    throw new InvalidOperationException(
                        "This transfer has entered processing or needs review and can no longer be cancelled here. Refresh its details or report a problem.");

                await ReleaseUnexecutedDailyAsync(transfer, reason, userId, ct);
                if (state.Reservation is not null)
                    await _reservations.ReleaseAsync(
                        state.Reservation.Id, transfer.TotalPayableAmount, reason, userId, ct);

                _transferStatusService.ApplyTransition(transfer, TransferStatus.Cancelled,
                    new TransferStatusTransitionContext(
                        Source: "Business", Reason: reason, ChangedByUserId: userId,
                        EventType: "TRANSFER_CANCELLED", Title: "Transfer cancelled",
                        Description: state.Reservation is null
                            ? "The business transfer was cancelled before processing."
                            : "The business transfer was cancelled before processing. Its reserved amount and fee are available in the business wallet again."));
                await _db.SaveChangesAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw new InvalidOperationException(
                "The transfer or wallet changed during cancellation. Refresh its details and try again.");
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        return await GetTransferAsync(userId, transferId, ct);
    }

    public async Task<PagedResult<BusinessTransferDto>> GetTransfersAsync(
        Guid userId,
        int page,
        int pageSize,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ViewTransfers, ct);
        return await _db.Transfers
            .AsNoTracking()
            .Where(x => x.BusinessProfileId == access.BusinessProfileId && !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new BusinessTransferDto(
                x.Id,
                x.Reference,
                x.BusinessProfileId!.Value,
                x.BusinessBeneficiaryId!.Value,
                x.BusinessBeneficiary!.Name,
                x.BusinessBeneficiaryBankAccountId,
                x.BusinessBeneficiaryMobileWalletId,
                x.TransferQuoteId,
                x.TransferType,
                x.Purpose,
                x.PurposeNote,
                x.SourceCountryCode,
                x.DestinationCountryCode,
                x.SourceCurrencyCode,
                x.DestinationCurrencyCode,
                x.SourceAmount,
                x.DestinationAmount,
                x.FeeAmount,
                x.TotalPayableAmount,
                x.CustomerRate,
                x.Status,
                x.BusinessFundingSource ?? BusinessFundingSource.BusinessWallet,
                x.ApprovalStatus,
                x.RequiredApprovals,
                x.ApprovalCount,
                x.RequestedByUserId,
                x.SubmittedForApprovalAt,
                x.ApprovedAt,
                x.RejectedAt,
                x.ApprovalRejectionReason,
                x.ProviderTransferId,
                x.ProviderReference,
                x.CreatedAt,
                x.LastUpdatedAt))
            .PaginateAsync(page, pageSize, ct);
    }

    public async Task<BusinessTransferDetailsDto> ApproveAsync(
        Guid userId,
        Guid transferId,
        BusinessTransferDecisionRequestDto request,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ApproveTransfers, ct);
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await LockBusinessTransferAsync(access.BusinessProfileId, transferId, ct);

        var transfer = await BusinessTransferQuery(access.BusinessProfileId)
            .FirstOrDefaultAsync(x => x.Id == transferId, ct)
            ?? throw new InvalidOperationException("Business transfer not found.");

        if (transfer.ApprovalStatus != BusinessApprovalStatus.Pending || transfer.Status != TransferStatus.PendingApproval)
        {
            throw new InvalidOperationException("Only a transfer pending approval can be approved.");
        }

        if (!access.AllowTransferCreatorApproval && transfer.RequestedByUserId == userId)
        {
            throw new InvalidOperationException("The transfer creator cannot approve this transfer.");
        }

        var alreadyActioned = await _db.BusinessApprovals.AnyAsync(x =>
            x.TransferId == transfer.Id &&
            x.ActionedByUserId == userId,
            ct);
        if (alreadyActioned)
        {
            throw new InvalidOperationException("This user has already actioned the transfer approval.");
        }

        await EnsureBusinessAcceptanceAsync(access.BusinessProfileId, ct);
        await _dailyLimits.EnsureReservedAsync(ComplianceDailyLimitOperationType.Transfer, transfer.Id,
            BusinessDailySubject(access.BusinessProfileId), transfer.SourceCurrencyCode, transfer.SourceAmount, ct);

        _db.BusinessApprovals.Add(new BusinessApproval
        {
            BusinessProfileId = access.BusinessProfileId,
            TransferId = transfer.Id,
            ActionedByUserId = userId,
            Action = BusinessApprovalAction.Approved,
            Comment = Clean(request.Comment, 1000)
        });
        transfer.ApprovalCount++;
        transfer.LastUpdatedAt = DateTime.UtcNow;
        transfer.LastUpdatedByUserId = userId;

        if (transfer.ApprovalCount >= transfer.RequiredApprovals)
        {
            transfer.ApprovalStatus = BusinessApprovalStatus.Approved;
            transfer.ApprovedAt = DateTime.UtcNow;
            transfer.FinalApprovedByUserId = userId;

            _transferStatusService.ApplyTransition(
                transfer,
                TransferStatus.PendingPayment,
                new TransferStatusTransitionContext(
                    Source: "BusinessApproval",
                    Reason: "The required business approvals were completed.",
                    ChangedByUserId: userId,
                    EventType: "BUSINESS_TRANSFER_APPROVED",
                    Title: "Transfer approved",
                    Description: "The transfer has been approved and is waiting for funding confirmation."));

            await _fundingService.PrepareApprovedTransferFundingAsync(
                transfer,
                userId,
                "BusinessApproval",
                ct);

            await _notifications.QueueBusinessAsync(
                access.BusinessProfileId,
                "Business transfer approved",
                $"Transfer {transfer.Reference} completed its required approval workflow.",
                "Transfer",
                transfer.Id,
                ct);
        }

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetTransferAsync(userId, transfer.Id, ct);
    }

    public async Task<BusinessTransferDetailsDto> RejectAsync(
        Guid userId,
        Guid transferId,
        BusinessTransferDecisionRequestDto request,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ApproveTransfers, ct);
        var comment = Clean(request.Comment, 1000) ?? "Rejected by an authorized business approver.";

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await LockBusinessTransferAsync(access.BusinessProfileId, transferId, ct);
        var transfer = await BusinessTransferQuery(access.BusinessProfileId)
            .FirstOrDefaultAsync(x => x.Id == transferId, ct)
            ?? throw new InvalidOperationException("Business transfer not found.");

        if (transfer.ApprovalStatus != BusinessApprovalStatus.Pending || transfer.Status != TransferStatus.PendingApproval)
        {
            throw new InvalidOperationException("Only a transfer pending approval can be rejected.");
        }

        if (!access.AllowTransferCreatorApproval && transfer.RequestedByUserId == userId)
        {
            throw new InvalidOperationException("The transfer creator cannot reject this transfer.");
        }

        var alreadyActioned = await _db.BusinessApprovals.AnyAsync(x =>
            x.TransferId == transfer.Id &&
            x.ActionedByUserId == userId,
            ct);
        if (alreadyActioned)
        {
            throw new InvalidOperationException("This user has already actioned the transfer approval.");
        }

        _db.BusinessApprovals.Add(new BusinessApproval
        {
            BusinessProfileId = access.BusinessProfileId,
            TransferId = transfer.Id,
            ActionedByUserId = userId,
            Action = BusinessApprovalAction.Rejected,
            Comment = comment
        });

        transfer.ApprovalStatus = BusinessApprovalStatus.Rejected;
        transfer.RejectedAt = DateTime.UtcNow;
        transfer.RejectedByUserId = userId;
        transfer.ApprovalRejectionReason = comment;

        _transferStatusService.ApplyTransition(
            transfer,
            TransferStatus.Rejected,
            new TransferStatusTransitionContext(
                Source: "BusinessApproval",
                Reason: comment,
                ChangedByUserId: userId,
                EventType: "BUSINESS_TRANSFER_REJECTED",
                Title: "Transfer rejected",
                Description: comment));

        await ReleaseUnexecutedDailyAsync(transfer, comment, userId, ct);
        _fundingService.ReleaseTransferReservation(
            transfer,
            comment,
            userId,
            "BusinessApproval");

        await _notifications.QueueBusinessAsync(
            access.BusinessProfileId,
            "Business transfer rejected",
            $"Transfer {transfer.Reference} was rejected. {comment}",
            "Transfer",
            transfer.Id,
            ct);

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetTransferAsync(userId, transfer.Id, ct);
    }

    public async Task<BusinessTransferReportDto> GetReportAsync(
        Guid userId,
        DateTime? from,
        DateTime? to,
        CancellationToken ct = default)
    {
        var access = await _accessService.EnsurePermissionAsync(userId, BusinessPermission.ViewReports, ct);
        var query = _db.Transfers.AsNoTracking()
            .Where(x => x.BusinessProfileId == access.BusinessProfileId && !x.IsDeleted);

        if (from.HasValue)
        {
            query = query.Where(x => x.CreatedAt >= from.Value.ToUniversalTime());
        }
        if (to.HasValue)
        {
            query = query.Where(x => x.CreatedAt < to.Value.ToUniversalTime().AddDays(1));
        }

        var rows = await query.Select(x => new
        {
            x.Status,
            x.ApprovalStatus,
            x.SourceCurrencyCode,
            x.DestinationCurrencyCode,
            x.SourceAmount,
            x.DestinationAmount
        }).ToListAsync(ct);

        return new BusinessTransferReportDto(
            rows.Count,
            rows.Count(x => x.ApprovalStatus == BusinessApprovalStatus.Pending),
            rows.Count(x => x.Status is TransferStatus.PaymentReceived or TransferStatus.Processing or TransferStatus.PayoutInitiated),
            rows.Count(x => x.Status == TransferStatus.Completed),
            rows.Count(x => x.Status is TransferStatus.Failed or TransferStatus.Rejected),
            rows.Sum(x => x.SourceAmount),
            rows.Sum(x => x.DestinationAmount),
            rows.GroupBy(x => x.SourceCurrencyCode).ToDictionary(x => x.Key, x => x.Sum(y => y.SourceAmount)),
            rows.GroupBy(x => x.DestinationCurrencyCode).ToDictionary(x => x.Key, x => x.Sum(y => y.DestinationAmount)));
    }

    private static ComplianceDailyLimitSubjectKey BusinessDailySubject(Guid businessProfileId) =>
        new(ComplianceDailyLimitSubjectType.BusinessProfile, businessProfileId, businessProfileId);

    private async Task EnsureBusinessAcceptanceAsync(Guid businessProfileId, CancellationToken ct)
    {
        if (_dailyLimits.IsEnabled)
            await _complianceGate.EnsureBusinessCanInitiateMoneyMovementAsync(businessProfileId,
                _remittanceProvider.ProviderCode, ct);
    }

    private async Task ReleaseUnexecutedDailyAsync(Transfer transfer, string reason, Guid actorId, CancellationToken ct)
    {
        if (await _db.Payouts.AsNoTracking().AnyAsync(x => x.TransferId == transfer.Id, ct))
            throw new InvalidOperationException("This transfer has a payout attempt and requires reconciliation before cancellation or rejection.");
        var receipt = await _dailyLimits.FindReservationAsync(ComplianceDailyLimitOperationType.Transfer, transfer.Id,
            BusinessDailySubject(transfer.BusinessProfileId!.Value), transfer.SourceCurrencyCode, transfer.SourceAmount, ct);
        if (receipt is null) return; // Cancelling an unmetered old instruction creates no outgoing exposure.
        if (receipt.Status == ComplianceDailyLimitReservationStatus.Consumed)
            throw new InvalidOperationException("This transfer has recorded outgoing execution and requires review.");
        await _dailyLimits.ReleaseAsync(receipt.ReservationId, reason, actorId, ct);
    }

    private async Task<Transfer> LockBusinessTransferAsync(Guid businessProfileId, Guid transferId, CancellationToken ct)
    {
        // Daily subject/operation locks precede the transfer row on every caller.
        // The detached facts are compared again after waiting for its row lock.
        var snapshot = await _db.Transfers.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == transferId && x.BusinessProfileId == businessProfileId && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Business transfer not found.");
        await _dailyLimits.FindReservationAsync(ComplianceDailyLimitOperationType.Transfer, transferId,
            BusinessDailySubject(businessProfileId), snapshot.SourceCurrencyCode, snapshot.SourceAmount, ct);
        _db.ChangeTracker.Clear();
        var transfer = await _db.Transfers.FromSqlInterpolated(
            $"SELECT * FROM \"Transfers\" WHERE \"Id\" = {transferId} AND \"BusinessProfileId\" = {businessProfileId} AND NOT \"IsDeleted\" FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("Business transfer not found.");
        if (transfer.SourceAmount != snapshot.SourceAmount || transfer.SourceCurrencyCode != snapshot.SourceCurrencyCode)
            throw new InvalidOperationException("The transfer principal changed. Refresh before continuing.");
        return transfer;
    }

    private IQueryable<Transfer> BusinessTransferQuery(Guid businessProfileId) =>
        _db.Transfers
            .Include(x => x.BusinessBeneficiary)
            .Include(x => x.BusinessBeneficiaryBankAccount)
            .Include(x => x.BusinessBeneficiaryMobileWallet)
            .Include(x => x.TimelineEvents)
            .Where(x => x.BusinessProfileId == businessProfileId && !x.IsDeleted);

    private async Task<(bool CanCancel, FinancialReservation? Reservation)> GetCancellationStateAsync(
        Transfer transfer, bool tracking, CancellationToken ct)
    {
        var hasPayout = await _db.Payouts.AsNoTracking().AnyAsync(x => x.TransferId == transfer.Id, ct);
        var hasReceivedCollection = await _db.Collections.AsNoTracking().AnyAsync(x =>
            x.TransferId == transfer.Id &&
            (x.ConfirmedAt.HasValue || x.RefundInitiatedAt.HasValue || x.RefundedAt.HasValue ||
             x.Status == CollectionStatus.Successful || x.Status == CollectionStatus.RefundPending ||
             x.Status == CollectionStatus.Refunded || x.Status == CollectionStatus.RefundFailed), ct);
        var query = _db.FinancialReservations.Include(x => x.FinancialAccount)
            .Where(x => x.RelatedEntityType == nameof(Transfer) && x.RelatedEntityId == transfer.Id);
        var reservations = await (tracking ? query : query.AsNoTracking()).ToListAsync(ct);
        return (BusinessTransferCancellationPolicy.CanCancel(transfer, reservations, hasPayout, hasReceivedCollection),
            reservations.Count == 1 ? reservations[0] : null);
    }

    private async Task<BusinessTransferDetailsDto> ToDetailsDtoAsync(Transfer transfer, bool canCancel, CancellationToken ct)
    {
        var approvals = await _db.BusinessApprovals.AsNoTracking()
            .Where(x => x.TransferId == transfer.Id)
            .OrderBy(x => x.ActionedAt)
            .Select(x => new BusinessApprovalDto(x.Id, x.ActionedByUserId, x.Action, x.Comment, x.ActionedAt))
            .ToListAsync(ct);

        return new BusinessTransferDetailsDto(
            ToDto(transfer),
            approvals,
            transfer.TimelineEvents.OrderBy(x => x.OccurredAt)
                .Select(x => new BusinessTransferTimelineDto(x.EventType, x.Title, x.Description, x.OccurredAt))
                .ToList(),
            canCancel);
    }

    private static BusinessTransferDto ToDto(Transfer x) =>
        new(
            x.Id,
            x.Reference,
            x.BusinessProfileId!.Value,
            x.BusinessBeneficiaryId!.Value,
            x.BusinessBeneficiary?.Name ?? "",
            x.BusinessBeneficiaryBankAccountId,
            x.BusinessBeneficiaryMobileWalletId,
            x.TransferQuoteId,
            x.TransferType,
            x.Purpose,
            x.PurposeNote,
            x.SourceCountryCode,
            x.DestinationCountryCode,
            x.SourceCurrencyCode,
            x.DestinationCurrencyCode,
            x.SourceAmount,
            x.DestinationAmount,
            x.FeeAmount,
            x.TotalPayableAmount,
            x.CustomerRate,
            x.Status,
            x.BusinessFundingSource ?? BusinessFundingSource.BusinessWallet,
            x.ApprovalStatus,
            x.RequiredApprovals,
            x.ApprovalCount,
            x.RequestedByUserId,
            x.SubmittedForApprovalAt,
            x.ApprovedAt,
            x.RejectedAt,
            x.ApprovalRejectionReason,
            x.ProviderTransferId,
            x.ProviderReference,
            x.CreatedAt,
            x.LastUpdatedAt);

    private async Task<TransferFee> GetFeeAsync(
        string sourceCurrency,
        string destinationCurrency,
        TransferType transferType,
        decimal amount,
        CancellationToken ct) =>
        await TransferFeePolicy.MatchingRules(
                _db.TransferFees.AsNoTracking(), sourceCurrency, destinationCurrency, transferType, amount)
            .SingleOrDefaultAsync(ct)
        ?? throw new InvalidOperationException("Transfer fee is not configured for this business currency direction and amount.");

    private async Task<string> ResolveQuoteSourceCountryAsync(
        string registeredCountry, string? operatingCountry, string currency, CancellationToken ct)
    {
        var candidates = await _db.CountryAssets.AsNoTracking()
            .Where(x => x.AssetCode == currency && x.Country.IsSupported && x.Country.IsSendCountry &&
                x.Asset.IsSupported && x.Asset.BusinessEnabled && x.CanSend &&
                (x.CountryCode == registeredCountry || x.CountryCode == operatingCountry))
            .Select(x => x.CountryCode).Distinct().ToListAsync(ct);
        return BusinessTransferCountrySelectionPolicy.Source(registeredCountry, operatingCountry, currency, candidates);
    }

    private async Task<string> ResolveQuoteDestinationCountryAsync(
        Guid businessProfileId, Guid? beneficiaryId, string currency, TransferType transferType, CancellationToken ct)
    {
        var candidates = await _db.CountryAssets.AsNoTracking()
            .Where(x => x.AssetCode == currency && x.Country.IsSupported && x.Country.IsReceiveCountry &&
                x.Asset.IsSupported && x.Asset.BusinessEnabled && x.CanReceive)
            .Select(x => x.CountryCode).Distinct().ToListAsync(ct);

        string? beneficiaryCountry = null;
        if (beneficiaryId.HasValue)
        {
            var beneficiary = await _db.BusinessBeneficiaries.AsNoTracking()
                .Include(x => x.BankAccounts)
                .Where(x => x.Id == beneficiaryId.Value && x.BusinessProfileId == businessProfileId &&
                    x.IsActive && !x.IsDeleted)
                .SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("The selected business beneficiary is unavailable.");
            if (!BusinessTransferRecipientEligibilityPolicy.HasReadyDestination(beneficiary, currency))
                throw new InvalidOperationException("The selected beneficiary needs a ready payout destination in the receiving currency.");
            ValidateBeneficiaryType(beneficiary.BeneficiaryType, transferType);
            beneficiaryCountry = beneficiary.CountryCode;
        }

        return BusinessTransferCountrySelectionPolicy.Destination(currency, candidates, beneficiaryCountry);
    }

    private async Task EnsureCorridorAsync(string countryCode, string currencyCode, bool sending, CancellationToken ct)
    {
        var exists = await _db.CountryAssets.AsNoTracking().AnyAsync(x =>
            x.CountryCode == countryCode &&
            x.AssetCode == currencyCode &&
            x.Country.IsSupported &&
            x.Asset.IsSupported &&
            x.Asset.BusinessEnabled &&
            (sending
                ? x.CanSend && x.Country.IsSendCountry
                : x.CanReceive && x.Country.IsReceiveCountry),
            ct);
        if (!exists)
        {
            throw new InvalidOperationException(
                $"Currency '{currencyCode}' is not supported for {(sending ? "sending from" : "receiving in")} country '{countryCode}'.");
        }
    }

    private async Task EnsureApprovalCapacityAsync(
        BusinessAccessContext access,
        Guid creatorUserId,
        BusinessPermission approvalPermission,
        CancellationToken ct)
    {
        var approverIds = new HashSet<Guid>();

        if (access.AllowTransferCreatorApproval || access.OwnerUserId != creatorUserId)
            approverIds.Add(access.OwnerUserId);

        var members = await _db.BusinessUsers.AsNoTracking()
            .Where(x =>
                x.BusinessProfileId == access.BusinessProfileId &&
                x.IsActive &&
                !x.IsDeleted)
            .Select(x => new { x.UserId, x.Role, x.Permissions })
            .ToListAsync(ct);

        foreach (var member in members)
        {
            if (!access.AllowTransferCreatorApproval && member.UserId == creatorUserId)
                continue;

            var permissions = member.Permissions == BusinessPermission.None
                ? BusinessAccessService.DefaultPermissions(member.Role)
                : member.Permissions;

            if ((permissions & approvalPermission) == approvalPermission)
                approverIds.Add(member.UserId);
        }

        if (approverIds.Count < access.RequiredTransferApprovals)
        {
            throw new InvalidOperationException(
                $"The business requires {access.RequiredTransferApprovals} approval(s), but only {approverIds.Count} eligible approver(s) are available.");
        }
    }

    private static bool RequiresApproval(BusinessAccessContext access, decimal totalPayable) =>
        access.RequiresTransferApproval &&
        (!access.TransferApprovalThreshold.HasValue || totalPayable >= access.TransferApprovalThreshold.Value);

    private static void ValidateQuote(TransferQuote quote)
    {
        if (quote.IsUsed) throw new InvalidOperationException("Transfer quote has already been used.");
        if (quote.IsExpired) throw new InvalidOperationException("Transfer quote has expired. Create a new quote.");
        if (quote.TransferType is not TransferType.BusinessToConsumer and not TransferType.BusinessToBusiness)
            throw new InvalidOperationException("The selected quote is not a business transfer quote.");
    }

    private static void ValidateBeneficiaryType(BusinessBeneficiaryType beneficiaryType, TransferType transferType)
    {
        if (beneficiaryType == BusinessBeneficiaryType.Business && transferType != TransferType.BusinessToBusiness)
            throw new InvalidOperationException("A business beneficiary requires a BusinessToBusiness quote.");
        if (beneficiaryType == BusinessBeneficiaryType.Individual && transferType != TransferType.BusinessToConsumer)
            throw new InvalidOperationException("An individual beneficiary requires a BusinessToConsumer quote.");
    }

    private static void ValidateDestinationSelection(Guid? bankAccountId, Guid? mobileWalletId)
    {
        if (bankAccountId.HasValue == mobileWalletId.HasValue)
            throw new InvalidOperationException("Select exactly one beneficiary bank account or mobile wallet.");
    }

    private async Task ValidateDestinationAsync(
        BusinessBeneficiary beneficiary,
        TransferQuote quote,
        BusinessBeneficiaryBankAccount? bankAccount,
        BusinessBeneficiaryMobileWallet? mobileWallet,
        CancellationToken ct)
    {
        if (!string.Equals(beneficiary.CountryCode, quote.DestinationCountryCode, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The beneficiary country does not match the quote destination country.");

        if (quote.DestinationCurrencyCode == "CAD")
        {
            if (bankAccount is not null || mobileWallet is not null)
                throw new InvalidOperationException("Interac payouts use the beneficiary email, not a bank account.");
            BusinessBeneficiaryInteracPolicy.Validate(beneficiary);
            return;
        }

        if (bankAccount is not null)
        {
            if (!string.Equals(bankAccount.CountryCode, quote.DestinationCountryCode, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(bankAccount.CurrencyCode, quote.DestinationCurrencyCode, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The bank account does not match the quote destination corridor.");

            if (!BusinessBeneficiaryPayoutPolicy.IsReady(bankAccount))
                throw new InvalidOperationException("The bank account needs complete currency-specific payout routing details.");

            if (!await IsBankDestinationEligibleForProviderAsync(
                    PayoutDestinationType.BusinessBeneficiaryBankAccount,
                    bankAccount.Id,
                    quote.ProviderCode,
                    BusinessBeneficiaryPayoutPolicy.IsReady(bankAccount),
                    ct))
            {
                throw new InvalidOperationException(
                    "The beneficiary bank account is not eligible for the selected payout provider.");
            }
        }

        if (mobileWallet is not null)
        {
            if (!string.Equals(mobileWallet.CountryCode, quote.DestinationCountryCode, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(mobileWallet.CurrencyCode, quote.DestinationCurrencyCode, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The mobile wallet does not match the quote destination corridor.");
            if (!mobileWallet.IsVerified)
                throw new InvalidOperationException("The beneficiary mobile wallet must be verified before transfer creation.");
        }
    }

    private async Task<bool> IsBankDestinationEligibleForProviderAsync(
        PayoutDestinationType destinationType,
        Guid destinationId,
        string providerCode,
        bool fallbackPayoutReady,
        CancellationToken ct)
    {
        if (!Enum.TryParse<ProviderCode>(providerCode, true, out var parsedProviderCode))
        {
            return fallbackPayoutReady;
        }

        var mapping = await _db.PayoutDestinationProviderMappings
            .AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.DestinationType == destinationType &&
                x.DestinationId == destinationId &&
                x.ProviderCode == parsedProviderCode &&
                !x.IsDeleted,
                ct);

        return mapping is null
            ? fallbackPayoutReady
            : mapping.IsActive && (mapping.IsVerified || fallbackPayoutReady);
    }

    private async Task<string> GenerateUniqueReferenceAsync(CancellationToken ct)
    {
        for (var i = 0; i < 5; i++)
        {
            var reference = _referenceGenerator.GenerateTransferReference();
            if (!await _db.Transfers.AsNoTracking().AnyAsync(x => x.Reference == reference, ct)) return reference;
        }
        throw new InvalidOperationException("Unable to generate a unique transfer reference.");
    }

    private static TransferQuoteDto ToQuoteDto(TransferQuote quote) => new()
    {
        Id = quote.Id,
        CustomerProfileId = quote.CustomerProfileId,
        BusinessProfileId = quote.BusinessProfileId,
        BusinessCustomerId = quote.BusinessCustomerId,
        SourceFinancialAccountId = quote.SourceFinancialAccountId,
        SourceCountryCode = quote.SourceCountryCode,
        DestinationCountryCode = quote.DestinationCountryCode,
        SourceCurrencyCode = quote.SourceCurrencyCode,
        DestinationCurrencyCode = quote.DestinationCurrencyCode,
        TransferType = quote.TransferType,
        SourceAmount = quote.SourceAmount,
        DestinationAmount = quote.DestinationAmount,
        ProviderRate = quote.ProviderRate,
        CustomerRate = quote.CustomerRate,
        FeeAmount = quote.FeeAmount,
        FeeCurrencyCode = quote.FeeCurrencyCode,
        TotalPayableAmount = quote.TotalPayableAmount,
        ProviderCode = quote.ProviderCode,
        ProviderQuoteId = quote.ProviderQuoteId,
        ExpiresAt = quote.ExpiresAt,
        IsUsed = quote.IsUsed,
        IsExpired = quote.IsExpired,
        CreatedAt = quote.CreatedAt
    };

    private static string NormalizeCountryCode(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Country code is required.");

        var code = value.Trim().ToUpperInvariant();
        if (code.Length > 10)
            throw new InvalidOperationException("Country code cannot exceed 10 characters.");

        return code;
    }

    private static string NormalizeAssetCode(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Asset code is required.");

        var code = value.Trim().ToUpperInvariant();
        if (code.Length > 20)
            throw new InvalidOperationException("Asset code cannot exceed 20 characters.");

        return code;
    }

    private static string? Clean(string? value, int? maxLength = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = value.Trim();
        if (maxLength.HasValue && cleaned.Length > maxLength.Value)
            throw new InvalidOperationException($"Value cannot exceed {maxLength.Value} characters.");
        return cleaned;
    }
}
