using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using KorridorX.Models.Webhooks;
using KorridorX.Models.EmbeddedFinance;
using KorridorX.Models.WalletWithdrawals;
using KorridorX.Providers.Remittance;
using KorridorX.Services.Payments;
using KorridorX.Services.PaymentChannels;
using KorridorX.Services.Compliance;
using KorridorX.Services.EmbeddedFinance;
using KorridorX.Services.DigitalAssets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace KorridorX.Services.Webhooks;

public class BlaaizWebhookService : IBlaaizWebhookService
{
    private readonly SignaOptions _signaOptions;
    private readonly AppDbContext _db;
    private readonly BlaaizOptions _options;
    private readonly ICollectionStatusService _collectionStatusService;
    private readonly IPayoutStatusService _payoutStatusService;
    private readonly IRemittanceProvider _provider;
    private readonly IComplianceScreeningService _screeningService;
    private readonly IEmbeddedInboundCollectionService _embeddedInboundCollections;
    private readonly IEmbeddedPayoutSettlementService _embeddedPayoutSettlement;
    private readonly IDigitalAssetDepositIntentSettlementService _digitalAssetDepositIntents;
    private readonly BusinessKybNotificationService _kybNotifications;
    private readonly WalletDepositAccountService _walletDepositAccounts;
    private readonly InteracDepositService _interacDeposits;
    private readonly InteracAdminService _interacRoutes;

    public BlaaizWebhookService(
        AppDbContext db,
        IOptions<BlaaizOptions> options,
        ICollectionStatusService collectionStatusService,
        IPayoutStatusService payoutStatusService,
        IRemittanceProvider provider,
        IComplianceScreeningService screeningService,
        IEmbeddedInboundCollectionService embeddedInboundCollections,
        IEmbeddedPayoutSettlementService embeddedPayoutSettlement,
        IDigitalAssetDepositIntentSettlementService digitalAssetDepositIntents,
        BusinessKybNotificationService kybNotifications,
        WalletDepositAccountService walletDepositAccounts,
        InteracDepositService interacDeposits, InteracAdminService interacRoutes,
        IOptions<SignaOptions>? signaOptions = null)
    {
        _signaOptions = signaOptions?.Value ?? new();
        _db = db;
        _options = options.Value;
        _collectionStatusService = collectionStatusService;
        _payoutStatusService = payoutStatusService;
        _provider = provider;
        _screeningService = screeningService;
        _embeddedInboundCollections = embeddedInboundCollections;
        _embeddedPayoutSettlement = embeddedPayoutSettlement;
        _digitalAssetDepositIntents = digitalAssetDepositIntents;
        _kybNotifications = kybNotifications;
        _walletDepositAccounts = walletDepositAccounts;
        _interacDeposits = interacDeposits;
        _interacRoutes = interacRoutes;
    }

    public Task<BlaaizWebhookResult> ProcessCollectionWebhookAsync(
        string rawPayload,
        string? signature,
        string? timestamp,
        CancellationToken ct = default) =>
        ProcessWebhookAsync(rawPayload, signature, timestamp, "collection", ct);

    public Task<BlaaizWebhookResult> ProcessPayoutWebhookAsync(
        string rawPayload,
        string? signature,
        string? timestamp,
        CancellationToken ct = default) =>
        ProcessWebhookAsync(rawPayload, signature, timestamp, "payout", ct);

    private async Task<BlaaizWebhookResult> ProcessWebhookAsync(
        string rawPayload,
        string? signature,
        string? timestamp,
        string expectedChannel,
        CancellationToken ct)
    {
        if (!_options.IsEnabled)
        {
            throw new InvalidOperationException("Blaaiz integration is disabled.");
        }

        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            throw new InvalidOperationException("Blaaiz webhook payload is empty.");
        }

        ValidateSignature(rawPayload, signature, timestamp);

        using var document = JsonDocument.Parse(rawPayload);
        var root = document.RootElement;
        var data = GetDataNode(root);

        var providerStatus = ReadOptionalString(data, root, "transaction_status", "status", "new_status");
        var type = ReadOptionalString(data, root, "type", "transaction_type");
        var eventType = ReadOptionalString(root, data, "event_type", "event")
            ?? (type?.StartsWith("auto_deposit_email.", StringComparison.OrdinalIgnoreCase) == true ? type : InferEventType(type, providerStatus, expectedChannel));
        var eventId = ReadOptionalString(root, data, "event_id")
            ?? CreateDeterministicEventId(eventType, rawPayload);

        var existing = await _db.WebhookEvents
            .AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.ProviderCode == ProviderCode.Blaaiz &&
                x.ProviderEventId == eventId,
                ct);

        var customerStatusEvent = eventType.Equals("customer.status_changed", StringComparison.OrdinalIgnoreCase);
        var payoutEvent = eventType.StartsWith("payout.", StringComparison.OrdinalIgnoreCase);
        var atomicFinancialEvent = customerStatusEvent || payoutEvent;
        var retryableEvent = payoutEvent || customerStatusEvent ||
            eventType.StartsWith("virtual_account.", StringComparison.OrdinalIgnoreCase) ||
            eventType.StartsWith("collection.", StringComparison.OrdinalIgnoreCase) ||
            eventType.StartsWith("auto_deposit_email.", StringComparison.OrdinalIgnoreCase);
        if (existing is not null && retryableEvent && existing.RawPayloadJson != rawPayload)
            throw new InvalidOperationException("A webhook event ID cannot be reused with a different payload.");

        // A provider may redeliver an older, retained bank deposit after its
        // schema/mapping was corrected. Only a fresh, valid signature reaches
        // this point, and the exact saved payload must still match. Do not turn
        // ignored events generally into a background financial replay queue.
        var retryIgnoredBankDeposit = existing is not null &&
            existing.ProcessingStatus == WebhookProcessingStatus.Ignored &&
            string.Equals(existing.EventType, eventType, StringComparison.OrdinalIgnoreCase) &&
            eventType.Equals("collection.completed", StringComparison.OrdinalIgnoreCase) &&
            ((providerStatus ?? EventStatus(eventType)).Trim().ToUpperInvariant() is "SUCCESSFUL" or "COMPLETED") &&
            !string.IsNullOrWhiteSpace(ReadTransactionId(data, root, "transaction_id", "provider_transaction_id", "collection_id")) &&
            !string.IsNullOrWhiteSpace(ReadVirtualBankAccountId(data, root));
        var retryEvent = existing is not null &&
            (existing.ProcessingStatus == WebhookProcessingStatus.Failed && retryableEvent || retryIgnoredBankDeposit);
        if (existing is not null && !retryEvent)
        {
            return new BlaaizWebhookResult(
                existing.Id,
                existing.EventType,
                existing.ProcessingStatus.ToString(),
                true);
        }

        if (retryEvent)
        {
            if (existing!.RawPayloadJson != rawPayload)
                throw new InvalidOperationException("A webhook event ID cannot be reused with a different payload.");
            var previousStatus = existing.ProcessingStatus;
            var claimed = await _db.WebhookEvents.Where(x => x.Id == existing.Id &&
                    x.ProcessingStatus == previousStatus)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ProcessingStatus, WebhookProcessingStatus.Processing), ct);
            if (claimed == 0)
                return new BlaaizWebhookResult(existing.Id, existing.EventType, WebhookProcessingStatus.Processing.ToString(), true);
        }

        var webhook = retryEvent
            ? await _db.WebhookEvents.SingleAsync(x => x.Id == existing!.Id, ct)
            : new WebhookEvent
        {
            ProviderCode = ProviderCode.Blaaiz,
            ProviderEventId = eventId,
            EventType = eventType,
            SignatureHeader = signature,
            TimestampHeader = timestamp,
            RawPayloadJson = rawPayload,
            ProcessingStatus = WebhookProcessingStatus.Processing,
            ReceivedAt = DateTime.UtcNow
        };

        webhook.ProcessingStatus = WebhookProcessingStatus.Processing;
        webhook.ErrorMessage = null;
        webhook.ProcessedAt = null;
        webhook.SignatureHeader = signature;
        webhook.TimestampHeader = timestamp;
        var attempt = new WebhookProcessingAttempt
        {
            WebhookEvent = webhook,
            WebhookEventId = webhook.Id,
            Status = WebhookProcessingStatus.Processing,
            StartedAt = DateTime.UtcNow
        };

        webhook.Attempts.Add(attempt);
        if (!retryEvent) _db.WebhookEvents.Add(webhook);
        else _db.Set<WebhookProcessingAttempt>().Add(attempt);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();

            var duplicate = await _db.WebhookEvents
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.ProviderCode == ProviderCode.Blaaiz &&
                    x.ProviderEventId == eventId,
                    ct);

            if (duplicate is not null)
            {
                return new BlaaizWebhookResult(
                    duplicate.Id,
                    duplicate.EventType,
                    duplicate.ProcessingStatus.ToString(),
                    true);
            }

            throw;
        }

        // Payout evidence, its exact capacity receipt, wallet effects and webhook outcome commit together.
        // Customer approval and its notification intent retain the same atomic boundary.
        IDbContextTransaction? customerTransaction = null;
        try
        {
            if (atomicFinancialEvent)
                customerTransaction = await _db.Database.BeginTransactionAsync(ct);
            var processed = await RouteEventAsync(eventType, root, data, rawPayload, ct);
            webhook.ProcessingStatus = processed
                ? WebhookProcessingStatus.Processed
                : WebhookProcessingStatus.Ignored;

            var now = DateTime.UtcNow;
            webhook.ProcessedAt = now;
            attempt.Status = webhook.ProcessingStatus;
            attempt.FinishedAt = now;

            await _db.SaveChangesAsync(ct);
            if (customerTransaction is not null)
                await customerTransaction.CommitAsync(ct);

            return new BlaaizWebhookResult(
                webhook.Id,
                webhook.EventType,
                webhook.ProcessingStatus.ToString(),
                false);
        }
        catch (Exception ex)
        {
            if (customerTransaction is not null)
            {
                await customerTransaction.RollbackAsync(CancellationToken.None);
                await customerTransaction.DisposeAsync();
                customerTransaction = null;
                _db.ChangeTracker.Clear();
                // The receipt/attempt were saved before the transaction began.
                webhook = await _db.WebhookEvents.SingleAsync(x => x.Id == webhook.Id, CancellationToken.None);
                attempt = await _db.Set<WebhookProcessingAttempt>().SingleAsync(x => x.Id == attempt.Id, CancellationToken.None);
            }
            var now = DateTime.UtcNow;
            webhook.ProcessingStatus = WebhookProcessingStatus.Failed;
            webhook.ErrorMessage = Truncate(ex.Message, 2000);
            webhook.ProcessedAt = now;
            attempt.Status = WebhookProcessingStatus.Failed;
            attempt.ErrorMessage = Truncate(ex.Message, 2000);
            attempt.FinishedAt = now;

            await _db.SaveChangesAsync(atomicFinancialEvent ? CancellationToken.None : ct);
            throw;
        }
        finally
        {
            if (customerTransaction is not null)
                await customerTransaction.DisposeAsync();
        }
    }

    private async Task<bool> RouteEventAsync(
        string eventType,
        JsonElement root,
        JsonElement data,
        string rawPayload,
        CancellationToken ct)
    {
        if (eventType.StartsWith("auto_deposit_email.", StringComparison.OrdinalIgnoreCase))
            return await _interacRoutes.ProcessRegistrationEventAsync(ReadOptionalString(data, root, "email") ?? "",
                ReadOptionalString(data, root, "status") ?? "", ct);

        if (eventType.StartsWith("virtual_account.", StringComparison.OrdinalIgnoreCase))
        {
            if (await _walletDepositAccounts.TryProcessAccountEventAsync(eventType, rawPayload, ct)) return true;
            return await new BlaaizVirtualAccountWebhookHandler(_db).ProcessAsync(eventType, rawPayload, ct);
        }

        if (eventType.Equals("customer.status_changed", StringComparison.OrdinalIgnoreCase))
        {
            return await ProcessCustomerStatusChangedAsync(root, data, ct);
        }

        if (eventType.StartsWith("collection.", StringComparison.OrdinalIgnoreCase) ||
            eventType.Equals("refund", StringComparison.OrdinalIgnoreCase) ||
            eventType.Equals("refund_initiated", StringComparison.OrdinalIgnoreCase))
        {
            return await ProcessCollectionEventAsync(eventType, root, data, rawPayload, ct);
        }

        if (eventType.StartsWith("payout.", StringComparison.OrdinalIgnoreCase))
        {
            return await ProcessPayoutEventAsync(eventType, root, data, rawPayload, ct);
        }

        return false;
    }

    private async Task<bool> ProcessCollectionEventAsync(
        string eventType,
        JsonElement root,
        JsonElement data,
        string rawPayload,
        CancellationToken ct)
    {
        var isRefund = eventType.Equals("refund", StringComparison.OrdinalIgnoreCase) ||
                       eventType.Equals("refund_initiated", StringComparison.OrdinalIgnoreCase);

        // For refund webhooks transaction_id identifies the original collection,
        // while refund_id identifies the provider refund transaction itself.
        var collectionTransactionId = ReadTransactionId(
            data,
            root,
            "transaction_id",
            "provider_transaction_id",
            "collection_id");

        var refundId = isRefund
            ? ReadOptionalString(data, root, "refund_id")
            : null;

        var collectionReference = isRefund
            ? ReadOptionalString(data, root, "collection_reference")
            : ReadOptionalString(data, root, "transaction_reference", "reference");

        var providerReference = isRefund
            ? ReadOptionalString(data, root, "refund_reference", "reference")
            : collectionReference;

        if (!isRefund && string.IsNullOrWhiteSpace(collectionTransactionId) &&
            await _interacDeposits.TryProcessAsync(rawPayload, ct)) return true;

        if (string.IsNullOrWhiteSpace(collectionTransactionId) &&
            string.IsNullOrWhiteSpace(collectionReference) &&
            string.IsNullOrWhiteSpace(refundId))
        {
            throw new InvalidOperationException(
                isRefund
                    ? "Refund webhook is missing collection or refund identification."
                    : "Collection webhook is missing transaction identification.");
        }

        if (!isRefund && !string.IsNullOrWhiteSpace(collectionTransactionId))
        {
            var digitalAssetHandled = await _digitalAssetDepositIntents.TryProcessProviderCollectionAsync(
                "BLAAIZ",
                collectionTransactionId,
                collectionReference,
                ReadOptionalString(data, root, "transaction_status", "status") ?? EventStatus(eventType),
                ReadOptionalString(data, root, "transaction_currency", "currency", "token"),
                ReadOptionalDecimal(data, root, "transaction_amount", "amount", "token_amount"),
                rawPayload,
                ReadOptionalDateTime(data, root, "updated_at", "date", "timestamp") ?? DateTime.UtcNow,
                ct);

            if (digitalAssetHandled)
                return true;
        }

        // Signature was verified before reaching this route. Dedicated wallet accounts
        // reconcile via provider verification and an atomic, replay-safe ledger update.
        if (!isRefund && !string.IsNullOrWhiteSpace(collectionTransactionId))
        {
            var incomingAmount = ReadOptionalDecimal(data, root, "transaction_amount", "amount");
            var incomingCurrency = ReadOptionalString(data, root, "transaction_currency", "currency");
            if (incomingAmount.HasValue && !string.IsNullOrWhiteSpace(incomingCurrency) &&
                await _walletDepositAccounts.TryProcessDepositAsync(new EmbeddedInboundCollectionRequest(
                    collectionTransactionId, collectionReference,
                    ReadOptionalString(data, root, "transaction_status", "status") ?? EventStatus(eventType),
                    incomingCurrency, incomingAmount.Value,
                    ReadOptionalDecimal(data, root, "transaction_amount_without_fee", "amount_without_fee"),
                    ReadOptionalDecimal(data, root, "fee", "transaction_fee"),
                    ReadOptionalString(data, root, "fee_currency", "transaction_currency", "currency"),
                    ReadVirtualBankAccountId(data, root),
                    ReadOptionalString(data, root, "customer_id"),
                    ReadOptionalString(data, root, "account_reference", "reservation_reference", "virtual_account_reference"),
                    ReadVirtualBankAccountNumber(data, root),
                    rawPayload, ReadOptionalDateTime(data, root, "updated_at", "date", "timestamp") ?? DateTime.UtcNow), ct)) return true;
        }

        // Preserve dedicated embedded customer accounts before considering unsolicited
        // CAD sender-email routing. These identifiers must never be replaced by email.
        if (!isRefund && !string.IsNullOrWhiteSpace(collectionTransactionId) &&
            string.Equals(ReadOptionalString(data, root, "transaction_currency", "currency"), "CAD", StringComparison.OrdinalIgnoreCase) &&
            !await _db.Collections.AsNoTracking().AnyAsync(x => !x.IsDeleted &&
                (x.ProviderCollectionId == collectionTransactionId || collectionReference != null && x.ProviderReference == collectionReference), ct))
        {
            var embeddedAmount = ReadOptionalDecimal(data, root, "transaction_amount", "amount");
            if (embeddedAmount.HasValue && await _embeddedInboundCollections.TryProcessBlaaizDepositAsync(new EmbeddedInboundCollectionRequest(
                collectionTransactionId, collectionReference, ReadOptionalString(data, root, "transaction_status", "status") ?? EventStatus(eventType),
                "CAD", embeddedAmount.Value, ReadOptionalDecimal(data, root, "transaction_amount_without_fee", "amount_without_fee"),
                ReadOptionalDecimal(data, root, "fee", "transaction_fee"), "CAD",
                ReadVirtualBankAccountId(data, root),
                ReadOptionalString(data, root, "customer_id"), ReadOptionalString(data, root, "account_reference", "reservation_reference", "virtual_account_reference"),
                ReadVirtualBankAccountNumber(data, root), rawPayload,
                ReadOptionalDateTime(data, root, "updated_at", "date", "timestamp") ?? DateTime.UtcNow), ct)) return true;
        }
        if (!isRefund && await _interacDeposits.TryProcessAsync(rawPayload, ct)) return true;

        var collection = await _db.Collections
            .Include(x => x.Transfer)
            .Include(x => x.Attempts)
            .FirstOrDefaultAsync(x =>
                !x.IsDeleted &&
                ((!string.IsNullOrWhiteSpace(collectionTransactionId) &&
                  x.ProviderCollectionId == collectionTransactionId) ||
                 (!string.IsNullOrWhiteSpace(collectionReference) &&
                  x.ProviderReference == collectionReference) ||
                 (!string.IsNullOrWhiteSpace(refundId) &&
                  x.ProviderRefundId == refundId)),
                ct);

        if (collection is null)
        {
            var inboundStatus = ReadOptionalString(data, root, "transaction_status", "status") ?? EventStatus(eventType);
            var inboundAmount = ReadOptionalDecimal(data, root, "transaction_amount", "amount");
            var inboundCurrency = ReadOptionalString(data, root, "transaction_currency", "currency");

            if (!isRefund && !string.IsNullOrWhiteSpace(collectionTransactionId) && inboundAmount.HasValue && !string.IsNullOrWhiteSpace(inboundCurrency))
            {
                var embeddedProcessed = await _embeddedInboundCollections.TryProcessBlaaizDepositAsync(
                    new EmbeddedInboundCollectionRequest(
                        collectionTransactionId,
                        collectionReference,
                        inboundStatus,
                        inboundCurrency,
                        inboundAmount.Value,
                        ReadOptionalDecimal(data, root, "transaction_amount_without_fee", "amount_without_fee"),
                        ReadOptionalDecimal(data, root, "fee", "transaction_fee"),
                        ReadOptionalString(data, root, "fee_currency", "transaction_currency", "currency"),
                        ReadVirtualBankAccountId(data, root),
                        ReadOptionalString(data, root, "customer_id"),
                        ReadOptionalString(data, root, "account_reference", "reservation_reference", "virtual_account_reference"),
                        ReadVirtualBankAccountNumber(data, root),
                        rawPayload,
                        ReadOptionalDateTime(data, root, "updated_at", "date", "timestamp") ?? DateTime.UtcNow),
                    ct);

                if (embeddedProcessed) return true;
            }

            return false;
        }

        var providerStatus = ReadOptionalString(data, root, "transaction_status", "status")
            ?? EventStatus(eventType);
        var mappedStatus = MapCollectionStatus(eventType, providerStatus);
        var amount = ReadOptionalDecimal(data, root, "transaction_amount", "amount");
        var providerFee = ReadOptionalDecimal(data, root, "fee", "transaction_fee");
        var amountWithoutFee = ReadOptionalDecimal(data, root, "transaction_amount_without_fee", "amount_without_fee");
        var currency = ReadOptionalString(data, root, "transaction_currency", "currency");
        var failureReason = ReadOptionalString(data, root, "failure_reason", "reason", "message");
        var occurredAt = ReadOptionalDateTime(data, root, "updated_at", "date", "timestamp")
            ?? DateTime.UtcNow;

        if (mappedStatus is CollectionStatus.Successful or
            CollectionStatus.Refunded or
            CollectionStatus.RefundFailed)
        {
            ValidateMoney(collection.Amount, collection.CurrencyCode, amount, currency);
        }

        if (isRefund)
        {
            collection.ProviderRefundId = refundId ?? collection.ProviderRefundId;
            collection.ProviderRefundReference = providerReference ?? collection.ProviderRefundReference;
            collection.RefundFailureReason = mappedStatus == CollectionStatus.RefundFailed
                ? failureReason ?? "The provider refund failed."
                : null;
            collection.LastRefundSyncedAt = DateTime.UtcNow;
        }

        var latestAttempt = collection.Attempts.OrderByDescending(x => x.AttemptedAt).FirstOrDefault();
        var metadata = JsonSerializer.Serialize(new
        {
            webhook = true,
            eventType,
            providerStatus,
            collectionTransactionId,
            collectionReference,
            refundId,
            providerReference
        });

        if (collection.Status == mappedStatus ||
            _collectionStatusService.CanTransition(collection.Status, mappedStatus))
        {
            await _collectionStatusService.ApplyTransitionAsync(
                collection,
                mappedStatus,
                new CollectionStatusTransitionContext(
                    Source: "Webhook",
                    Reason: failureReason ?? $"Blaaiz reported {providerStatus}.",
                    ProviderCollectionId: isRefund
                        ? collection.ProviderCollectionId
                        : collectionTransactionId,
                    ProviderReference: isRefund
                        ? collection.ProviderReference
                        : providerReference,
                    ProviderResponseId: isRefund ? refundId : collectionTransactionId,
                    ResponsePayloadJson: rawPayload,
                    MetadataJson: metadata,
                    OccurredAt: occurredAt),
                isRefund ? null : latestAttempt);
        }

        var providerTransactionId = isRefund ? refundId : collectionTransactionId;
        if (!string.IsNullOrWhiteSpace(providerTransactionId))
        {
            await UpsertProviderTransactionAsync(
                collection.TransferId,
                collection.Id,
                null,
                providerTransactionId,
                providerReference,
                isRefund ? "refund" : "collection",
                providerStatus,
                currency ?? collection.CurrencyCode,
                amount ?? collection.Amount,
                amountWithoutFee,
                providerFee,
                currency ?? collection.CurrencyCode,
                rawPayload,
                occurredAt,
                ct);
        }

        return true;
    }

    private async Task<bool> ProcessPayoutEventAsync(
        string eventType,
        JsonElement root,
        JsonElement data,
        string rawPayload,
        CancellationToken ct)
    {
        var transactionId = ReadTransactionId(data, root,
            "transaction_id", "provider_transaction_id", "payout_id");
        var reference = ReadOptionalString(data, root,
            "transaction_reference", "reference");

        if (string.IsNullOrWhiteSpace(transactionId) && string.IsNullOrWhiteSpace(reference))
        {
            throw new InvalidOperationException("Payout webhook is missing transaction identification.");
        }

        var candidates = _db.Payouts.Include(x => x.Transfer).Include(x => x.Attempts)
            .Where(x => !x.IsDeleted);
        // Old provider attempts remain addressable after an authorized retry changes the
        // payout's current provider ID. An identified result never falls back to a reference.
        if (!string.IsNullOrWhiteSpace(transactionId))
            candidates = candidates.Where(x => x.ProviderPayoutId == transactionId ||
                x.Attempts.Any(a => !a.IsDeleted && a.ProviderResponseId == transactionId) ||
                _db.ProviderTransactions.Any(t => !t.IsDeleted && t.ProviderCode == ProviderCode.Blaaiz &&
                    t.PayoutId == x.Id && t.ProviderTransactionId == transactionId));
        else
            candidates = candidates.Where(x => x.ProviderReference == reference ||
                _db.ProviderTransactions.Any(t => !t.IsDeleted && t.ProviderCode == ProviderCode.Blaaiz &&
                    t.PayoutId == x.Id && t.ProviderReference == reference));
        var matches = await candidates.Take(2).ToListAsync(ct);
        if (matches.Count > 1)
            throw new InvalidOperationException("The payout webhook has ambiguous transaction ownership.");
        var payout = matches.SingleOrDefault();
        if (payout is null) return false;
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            var storedIds = await _db.ProviderTransactions.AsNoTracking()
                .Where(t => !t.IsDeleted && t.ProviderCode == ProviderCode.Blaaiz &&
                    t.PayoutId == payout.Id && t.ProviderReference == reference)
                .Select(t => t.ProviderTransactionId).Distinct().Take(2).ToListAsync(ct);
            if (storedIds.Count > 1)
                throw new InvalidOperationException("The payout reference identifies multiple provider attempts.");
            transactionId = storedIds.SingleOrDefault() ??
                (string.Equals(reference, payout.ProviderReference, StringComparison.Ordinal) ? payout.ProviderPayoutId : null);
        }

        var providerStatus = ReadOptionalString(data, root, "transaction_status", "status")
            ?? EventStatus(eventType);
        var mappedStatus = MapPayoutStatus(eventType, providerStatus);
        var amount = ReadRecipientAmount(data) ?? ReadOptionalDecimal(data, root, "transaction_amount", "amount");
        var providerFee = ReadOptionalDecimal(data, root, "fee", "transaction_fee");
        var amountWithoutFee = ReadOptionalDecimal(data, root, "transaction_amount_without_fee", "amount_without_fee");
        var currency = ReadRecipientString(data, "currency")
            ?? ReadOptionalString(data, root, "transaction_currency", "currency");
        var failureReason = ReadOptionalString(data, root, "failure_reason", "reason", "message");
        var occurredAt = ReadOptionalDateTime(data, root, "updated_at", "date", "timestamp")
            ?? DateTime.UtcNow;

        if (mappedStatus == PayoutStatus.Successful)
        {
            ValidateMoney(payout.Amount, payout.CurrencyCode, amount, currency);
        }

        var exactAttempt = PayoutAttemptCorrelationPolicy.Resolve(payout, transactionId, reference);
        var metadata = JsonSerializer.Serialize(new
        {
            webhook = true,
            eventType,
            providerStatus,
            transactionId,
            reference
        });

        var payoutStatusChanged = false;
        // Fiat wallet withdrawals are reconciled by their own authoritative GET
        // workflow. This callback records provider evidence without mutating that
        // workflow's payout, wallet or daily-capacity state.
        var walletWithdrawal = payout.RelatedEntityType == nameof(FiatWalletWithdrawal);
        if (!walletWithdrawal && (exactAttempt?.ComplianceDailyLimitReservationId is not null || payout.Status == mappedStatus ||
            _payoutStatusService.CanTransition(payout.Status, mappedStatus)))
        {
            payoutStatusChanged = await _payoutStatusService.ApplyTransitionAsync(
                payout,
                mappedStatus,
                new PayoutStatusTransitionContext(
                    Source: "Webhook",
                    Reason: failureReason ?? $"Blaaiz reported {providerStatus}.",
                    ProviderPayoutId: transactionId,
                    ProviderReference: reference,
                    ProviderResponseId: transactionId,
                    ResponsePayloadJson: rawPayload,
                    MetadataJson: metadata,
                    OccurredAt: occurredAt,
                    IsAuthoritativeProviderOutcome: true),
                exactAttempt, ct);
        }

        if (payout.Purpose == PaymentOperationPurpose.Withdrawal &&
            payout.ContextEntityType == nameof(BusinessCustomer) && payout.ContextEntityId.HasValue)
        {
            await _embeddedPayoutSettlement.ApplyStatusEffectAsync(
                payout,
                payoutStatusChanged,
                ct);
        }

        if (!walletWithdrawal && payout.Transfer is not null &&
            PayoutAttemptCorrelationPolicy.IsCurrentProviderResult(payout, exactAttempt, transactionId))
        {
            payout.Transfer.ProviderTransferId = transactionId ?? payout.Transfer.ProviderTransferId;
            payout.Transfer.ProviderReference = reference ?? payout.Transfer.ProviderReference;
        }

        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            await UpsertProviderTransactionAsync(
                payout.TransferId,
                null,
                payout.Id,
                transactionId,
                reference,
                "payout",
                providerStatus,
                currency ?? payout.CurrencyCode,
                amount ?? payout.Amount,
                amountWithoutFee,
                providerFee,
                ReadOptionalString(data, root, "transaction_currency", "currency") ?? payout.Transfer?.SourceCurrencyCode ?? payout.CurrencyCode,
                rawPayload,
                occurredAt,
                ct);
        }

        return true;
    }

    private async Task<bool> ProcessCustomerStatusChangedAsync(
        JsonElement root,
        JsonElement data,
        CancellationToken ct)
    {
        var providerCustomerId = ReadRequiredString(data, root, "customer_id", "id");
        var providerStatus = ReadRequiredString(data, root, "new_status", "verification_status", "status")
            .ToUpperInvariant();
        var comment = ReadOptionalString(data, root, "comment", "rejection_reason");
        var updatedAt = ReadOptionalDateTime(data, root, "updated_at", "timestamp") ?? DateTime.UtcNow;

        var providerCustomer = await _db.ProviderCustomers
            .Include(x => x.CustomerProfile)
            .Include(x => x.BusinessProfile)
            .FirstOrDefaultAsync(x =>
                x.ProviderCode == ProviderCode.Blaaiz &&
                x.ProviderCustomerId == providerCustomerId &&
                !x.IsDeleted,
                ct);

        if (providerCustomer is null)
        {
            return false;
        }

        if (providerCustomer.BusinessProfileId.HasValue && providerCustomer.BusinessProfile is not null)
        {
            return await ProcessBusinessCustomerStatusAsync(
                providerCustomer,
                providerStatus,
                comment,
                updatedAt,
                ct);
        }

        if (providerCustomer.CustomerProfileId.HasValue && providerCustomer.CustomerProfile is not null)
        {
            return await ProcessIndividualCustomerStatusAsync(
                providerCustomer,
                providerStatus,
                comment,
                updatedAt,
                ct);
        }

        return false;
    }

    private async Task<bool> ProcessIndividualCustomerStatusAsync(
        ProviderCustomer providerCustomer,
        string providerStatus,
        string? comment,
        DateTime updatedAt,
        CancellationToken ct)
    {
        var customerProfileId = providerCustomer.CustomerProfileId!.Value;
        var customerProfile = providerCustomer.CustomerProfile!;
        if (_signaOptions.IsEnabled)
        {
            if (_db.Database.CurrentTransaction is null)
                throw new InvalidOperationException("Customer status processing requires its atomic transaction.");
            var profileKey = $"korridorx:signa-profile:{customerProfileId:D}";
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({profileKey}, 0))", ct);
            await _db.Entry(providerCustomer).ReloadAsync(ct);
            await _db.Entry(customerProfile).ReloadAsync(ct);
        }

        var kycProfile = await _db.KycProfiles
            .Include(x => x.Applications)
            .ThenInclude(x => x.Documents)
            .FirstOrDefaultAsync(x =>
                x.CustomerProfileId == customerProfileId &&
                !x.IsDeleted,
                ct);

        if (kycProfile is null)
        {
            return false;
        }

        var application = kycProfile.Applications
            .Where(x => !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefault();

        var status = MapProviderKycStatus(providerStatus);
        var now = DateTime.UtcNow;
        if (_signaOptions.IsEnabled)
        {
            var signa = await _db.SignaVerificationAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.CustomerProfileId == customerProfileId &&
                    x.KycApplicationId == (application == null ? Guid.Empty : application.Id) &&
                    x.IsCurrent && !x.IsDeleted, ct);
            if (signa is not null && (signa.AssociatedAtUtc.HasValue && updatedAt < signa.AssociatedAtUtc.Value ||
                status == KycStatus.Approved &&
                (signa.SessionStatus != SignaVerificationSessionStatus.Approved || signa.AmlStatus != "CLEAR" ||
                 signa.ProviderCustomerMappingId != providerCustomer.Id ||
                 signa.ProviderCustomerId != providerCustomer.ProviderCustomerId ||
                 signa.AssociationStatus != SignaCustomerAssociationStatus.Linked &&
                 signa.AssociationStatus != SignaCustomerAssociationStatus.AlreadyVerified)))
            {
                // Keep remote status as evidence, without promoting an incomplete hosted
                // attempt or allowing an old customer event to replace its newer outcome.
                if (!signa.AssociatedAtUtc.HasValue || updatedAt >= signa.AssociatedAtUtc.Value)
                {
                    providerCustomer.ProviderStatus = providerStatus;
                    providerCustomer.LastSyncedAt = now;
                    providerCustomer.LastUpdatedAt = now;
                }
                return true;
            }
        }

        providerCustomer.ProviderStatus = providerStatus;
        providerCustomer.LastSyncedAt = now;
        providerCustomer.LastUpdatedAt = now;

        kycProfile.Status = status;
        kycProfile.RejectionReason = status == KycStatus.Rejected ? comment : null;
        kycProfile.LastUpdatedAt = now;

        customerProfile.KycStatus = status;
        customerProfile.KycApprovedAt = status == KycStatus.Approved ? updatedAt : null;
        customerProfile.LastUpdatedAt = now;

        if (status == KycStatus.Approved)
        {
            kycProfile.ApprovedAt = updatedAt;
            kycProfile.RejectedAt = null;
        }
        else if (status == KycStatus.Rejected)
        {
            kycProfile.RejectedAt = updatedAt;
            kycProfile.ApprovedAt = null;
        }
        else
        {
            kycProfile.ApprovedAt = null;
            kycProfile.RejectedAt = null;
        }

        if (application is not null)
        {
            application.Status = status;
            application.ReviewedAt = status is KycStatus.Approved or KycStatus.Rejected ? updatedAt : null;
            application.ReviewNote = status == KycStatus.Rejected ? comment : null;
            application.LastUpdatedAt = now;

            foreach (var kycDocument in application.Documents.Where(x => !x.IsDeleted))
            {
                if (status == KycStatus.Rejected)
                {
                    kycDocument.IsAttachedToProvider = false;
                    kycDocument.RejectionReason = comment;
                }
                else if (status == KycStatus.Approved)
                {
                    kycDocument.RejectionReason = null;
                }

                kycDocument.LastUpdatedAt = now;
            }
        }

        if (status == KycStatus.Approved)
        {
            await _screeningService.ScreenCustomerAsync(
                customerProfileId,
                ScreeningReason.Onboarding,
                null,
                null,
                ct);
        }

        return true;
    }

    private async Task<bool> ProcessBusinessCustomerStatusAsync(
        ProviderCustomer providerCustomer,
        string providerStatus,
        string? comment,
        DateTime updatedAt,
        CancellationToken ct)
    {
        var businessProfileId = providerCustomer.BusinessProfileId!.Value;
        var businessProfile = providerCustomer.BusinessProfile!;
        // Share the existing submission/profile lock. Different provider event IDs
        // for the same transition must not race each other into duplicate emails.
        var lockKey = $"korridorx:business-kyb-profile:{businessProfileId:D}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
        await _db.Entry(providerCustomer).ReloadAsync(ct);
        await _db.Entry(businessProfile).ReloadAsync(ct);
        if (providerStatus is not ("VERIFIED" or "REJECTED" or "PROCESSING" or "PENDING"))
            throw new InvalidOperationException("Unsupported provider KYB status.");
        var status = MapProviderKybStatus(providerStatus);
        var now = DateTime.UtcNow;

        var application = await _db.BusinessKybApplications
            .Include(x => x.Owners)
            .Include(x => x.Documents)
            .Where(x => x.BusinessProfileId == businessProfileId && !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (application?.ReviewedAt is { } lastDecision && updatedAt < lastDecision)
            return false;

        var previousStatus = application?.Status ?? businessProfile.KybStatus;

        RemittanceBusinessCustomerResult? providerSnapshot = null;
        if (application is not null &&
            providerStatus is "VERIFIED" or "REJECTED" or "PROCESSING" or "PENDING")
        {
            providerSnapshot = await _provider.GetBusinessCustomerAsync(
                businessProfileId,
                providerCustomer.ProviderCustomerId,
                ct);

            if (!string.Equals(providerSnapshot.ProviderCustomerId, providerCustomer.ProviderCustomerId, StringComparison.Ordinal) ||
                !string.Equals(providerSnapshot.ProviderStatus, providerStatus, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "The current provider customer does not confirm this KYB status. Retry the original event after status synchronization.");
        }

        providerCustomer.ProviderStatus = providerSnapshot?.ProviderStatus ?? providerStatus;
        providerCustomer.MetadataJson = providerSnapshot?.RawResponseJson ?? providerCustomer.MetadataJson;
        providerCustomer.LastSyncedAt = now;
        providerCustomer.LastUpdatedAt = now;

        businessProfile.KybStatus = status;
        businessProfile.KybApprovedAt = status == KybStatus.Approved ? updatedAt : null;
        businessProfile.KybRejectedAt = status == KybStatus.Rejected ? updatedAt : null;
        businessProfile.KybRejectionReason = status == KybStatus.Rejected ? comment : null;
        businessProfile.LastUpdatedAt = now;

        if (application is null)
        {
            return true;
        }

        application.Status = status;
        application.ReviewedAt = status is KybStatus.Approved or KybStatus.Rejected ? updatedAt : null;
        application.ReviewNote = status == KybStatus.Rejected ? comment : null;
        application.ProviderResponseJson = providerSnapshot?.RawResponseJson ?? application.ProviderResponseJson;
        application.LastUpdatedAt = now;

        if (providerSnapshot is { } resolvedProviderSnapshot)
        {
            ApplyBusinessProviderSnapshot(application, resolvedProviderSnapshot);
        }

        if (status == KybStatus.Rejected)
        {
            var rejectionMessages = new List<string>();
            if (!string.IsNullOrWhiteSpace(comment)) rejectionMessages.Add(comment);

            rejectionMessages.AddRange(application.Owners
                .Where(x => !x.IsDeleted && string.Equals(x.ProviderStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                .SelectMany(x => ReadAdminComments(x.ProviderAdminCommentsJson)));

            rejectionMessages.AddRange(application.Documents
                .Where(x => !x.IsDeleted && string.Equals(x.ProviderStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                .SelectMany(x => ReadAdminComments(x.ProviderAdminCommentsJson)));

            var distinctMessages = rejectionMessages
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctMessages.Count > 0)
            {
                var combined = string.Join(" | ", distinctMessages);
                application.ReviewNote = combined;
                businessProfile.KybRejectionReason = combined;
            }
        }
        else if (status == KybStatus.Approved)
        {
            businessProfile.KybRejectionReason = null;
            application.ReviewNote = null;
            if (previousStatus != KybStatus.Approved)
                await _screeningService.ScreenBusinessAsync(
                    businessProfileId,
                    ScreeningReason.Onboarding,
                    null,
                    null,
                    ct);
        }

        await _kybNotifications.QueueStatusChangeAsync(application, previousStatus, ct);
        return true;
    }

    private static void ApplyBusinessProviderSnapshot(
        BusinessKybApplication application,
        RemittanceBusinessCustomerResult snapshot)
    {
        application.ProviderApplicationId = snapshot.ProviderCustomerId;

        foreach (var providerOwner in snapshot.Owners)
        {
            var owner = application.Owners.FirstOrDefault(x =>
                !x.IsDeleted &&
                !string.IsNullOrWhiteSpace(x.ProviderOwnerId) &&
                x.ProviderOwnerId == providerOwner.ProviderOwnerId);

            if (owner is null) continue;

            owner.ProviderStatus = providerOwner.ProviderStatus;
            owner.ProviderAdminCommentsJson = providerOwner.AdminCommentsJson;
            owner.RejectionReason = string.Equals(providerOwner.ProviderStatus, "REJECTED", StringComparison.OrdinalIgnoreCase)
                ? FirstAdminComment(providerOwner.AdminCommentsJson)
                : null;
            owner.LastUpdatedAt = DateTime.UtcNow;
        }

        foreach (var providerDocument in snapshot.Documents)
        {
            var document = application.Documents.FirstOrDefault(x =>
                !x.IsDeleted &&
                ((!string.IsNullOrWhiteSpace(x.ProviderDocumentId) &&
                  x.ProviderDocumentId == providerDocument.ProviderDocumentId) ||
                 (x.DocumentType == MapBusinessDocumentType(providerDocument.DocumentType) &&
                  string.Equals(x.Name, providerDocument.Name, StringComparison.OrdinalIgnoreCase))));

            if (document is null) continue;

            document.ProviderDocumentId = providerDocument.ProviderDocumentId;
            document.ProviderStatus = providerDocument.ProviderStatus;
            document.ProviderAdminCommentsJson = providerDocument.AdminCommentsJson;
            document.RejectionReason = string.Equals(providerDocument.ProviderStatus, "REJECTED", StringComparison.OrdinalIgnoreCase)
                ? FirstAdminComment(providerDocument.AdminCommentsJson)
                : null;
            document.LastUpdatedAt = DateTime.UtcNow;
        }
    }

    private static BusinessKybDocumentType MapBusinessDocumentType(string providerType) =>
        providerType.Trim().ToUpperInvariant() switch
        {
            "CERTIFICATE_OF_INCORPORATION" => BusinessKybDocumentType.CertificateOfIncorporation,
            "ARTICLES_OF_INCORPORATION" => BusinessKybDocumentType.ArticlesOfIncorporation,
            "BENEFICIAL_OWNERSHIP_CERTIFICATE" => BusinessKybDocumentType.BeneficialOwnershipCertificate,
            "INCORPORATION_DOCUMENTS" => BusinessKybDocumentType.IncorporationDocuments,
            "CAC_STATUS_REPORT" => BusinessKybDocumentType.CacStatusReport,
            "SHARE_REGISTER" => BusinessKybDocumentType.ShareRegister,
            "BANK_STATEMENT" => BusinessKybDocumentType.BankStatement,
            "PROOF_OF_ADDRESS" => BusinessKybDocumentType.ProofOfBusinessAddress,
            "TAX_DOCUMENT" => BusinessKybDocumentType.TaxDocument,
            _ => BusinessKybDocumentType.Other
        };

    private static string? FirstAdminComment(string? commentsJson) =>
        ReadAdminComments(commentsJson).FirstOrDefault();

    private static IReadOnlyList<string> ReadAdminComments(string? commentsJson)
    {
        if (string.IsNullOrWhiteSpace(commentsJson)) return [];

        try
        {
            return JsonSerializer.Deserialize<List<string>>(commentsJson) ?? [];
        }
        catch (JsonException)
        {
            return [commentsJson];
        }
    }

    private async Task UpsertProviderTransactionAsync(
        Guid? transferId,
        Guid? collectionId,
        Guid? payoutId,
        string providerTransactionId,
        string? providerReference,
        string transactionType,
        string providerStatus,
        string currencyCode,
        decimal amount,
        decimal? amountWithoutFee,
        decimal? providerFeeAmount,
        string? providerFeeCurrencyCode,
        string rawPayload,
        DateTime providerCreatedAt,
        CancellationToken ct)
    {
        var transaction = await _db.ProviderTransactions
            .FirstOrDefaultAsync(x =>
                x.ProviderCode == ProviderCode.Blaaiz &&
                x.ProviderTransactionId == providerTransactionId,
                ct);

        if (transaction is null)
        {
            transaction = new ProviderTransaction
            {
                ProviderCode = ProviderCode.Blaaiz,
                ProviderTransactionId = providerTransactionId
            };
            _db.ProviderTransactions.Add(transaction);
        }

        if (payoutId.HasValue && (transaction.CollectionId.HasValue ||
            transaction.PayoutId.HasValue && transaction.PayoutId != payoutId ||
            transaction.TransferId.HasValue && transaction.TransferId != transferId))
            throw new InvalidOperationException("The provider transaction belongs to a different payment operation.");
        transaction.TransferId = transferId;
        transaction.CollectionId = collectionId ?? transaction.CollectionId;
        transaction.PayoutId = payoutId ?? transaction.PayoutId;
        transaction.ProviderReference = providerReference ?? transaction.ProviderReference;
        transaction.TransactionType = transactionType;
        transaction.ProviderStatus = providerStatus;
        transaction.CurrencyCode = currencyCode;
        transaction.Amount = amount;
        transaction.AmountWithoutFee = amountWithoutFee ?? transaction.AmountWithoutFee;
        transaction.ProviderFeeAmount = providerFeeAmount ?? transaction.ProviderFeeAmount;
        transaction.ProviderFeeCurrencyCode = providerFeeCurrencyCode ?? transaction.ProviderFeeCurrencyCode;
        transaction.RawPayloadJson = rawPayload;
        transaction.ProviderCreatedAt = providerCreatedAt;
        transaction.LastSyncedAt = DateTime.UtcNow;
        transaction.LastUpdatedAt = DateTime.UtcNow;
    }

    // This parser accepts no external request. Administrative recovery first authenticates
    // the retained signature and uses the same receiving-identity readers as live delivery.
    internal static EmbeddedInboundCollectionRequest ReadRetainedBankDeposit(WebhookEvent receipt)
    {
        using var document = JsonDocument.Parse(receipt.RawPayloadJson);
        var root = document.RootElement;
        var data = GetDataNode(root);
        var type = ReadOptionalString(data, root, "type", "transaction_type");
        var explicitEvent = ReadOptionalString(root, data, "event_type", "event");
        var status = ReadOptionalString(data, root, "transaction_status", "status") ?? EventStatus(receipt.EventType);
        if (!receipt.EventType.Equals("collection.completed", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(explicitEvent) && !explicitEvent.Equals("collection.completed", StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(type) && !type.Equals("collection", StringComparison.OrdinalIgnoreCase)) ||
            status.Trim().ToUpperInvariant() is not ("SUCCESSFUL" or "COMPLETED"))
            throw new InvalidOperationException("Only retained successful dedicated-bank collection events can be recovered here.");
        var transactionId = ReadTransactionId(data, root, "transaction_id", "provider_transaction_id", "collection_id");
        var accountId = ReadVirtualBankAccountId(data, root);
        var currency = ReadOptionalString(data, root, "transaction_currency", "currency");
        var amount = ReadOptionalDecimal(data, root, "transaction_amount", "amount");
        if (string.IsNullOrWhiteSpace(transactionId) || string.IsNullOrWhiteSpace(accountId) ||
            string.IsNullOrWhiteSpace(currency) || amount is null or <= 0)
            throw new InvalidOperationException("The retained event needs an explicit receiving bank account, transaction, currency and positive amount.");
        return new(transactionId, ReadOptionalString(data, root, "transaction_reference", "reference"), status,
            currency, amount.Value, ReadOptionalDecimal(data, root, "transaction_amount_without_fee", "amount_without_fee"),
            ReadOptionalDecimal(data, root, "fee", "transaction_fee"),
            ReadOptionalString(data, root, "fee_currency", "transaction_currency", "currency"), accountId,
            ReadOptionalString(data, root, "customer_id"),
            ReadOptionalString(data, root, "account_reference", "reservation_reference", "virtual_account_reference"),
            ReadVirtualBankAccountNumber(data, root), receipt.RawPayloadJson,
            ReadOptionalDateTime(data, root, "updated_at", "date", "timestamp") ?? receipt.ReceivedAt);
    }

    private void ValidateSignature(string rawPayload, string? receivedSignature, string? timestamp)
    {
        if (string.IsNullOrWhiteSpace(_options.WebhookSigningSecret) ||
            string.IsNullOrWhiteSpace(receivedSignature) ||
            string.IsNullOrWhiteSpace(timestamp))
        {
            throw new UnauthorizedAccessException("Missing Blaaiz webhook signature information.");
        }

        var isValid = BlaaizWebhookSignature.IsValid(
            rawPayload,
            receivedSignature,
            timestamp,
            _options.WebhookSigningSecret,
            TimeSpan.FromMinutes(_options.WebhookTimestampToleranceMinutes),
            DateTimeOffset.UtcNow);

        if (!isValid)
            throw new UnauthorizedAccessException("Invalid or stale Blaaiz webhook signature.");
    }

    private static JsonElement GetDataNode(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object)
        {
            return data;
        }

        return root;
    }

    private static string CreateDeterministicEventId(string eventType, string rawPayload)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{eventType}:{rawPayload}"));
        return $"derived-{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    private static string InferEventType(string? type, string? status, string expectedChannel)
    {
        var channel = string.IsNullOrWhiteSpace(type) ? expectedChannel : type.Trim().ToLowerInvariant();
        var suffix = (status ?? "pending").Trim().ToUpperInvariant() switch
        {
            "SUCCESSFUL" or "COMPLETED" => "completed",
            "PROCESSING" => "processing",
            "FAILED" or "REJECTED" => "failed",
            "EXPIRED" => "expired",
            _ => "pending"
        };

        return $"{channel}.{suffix}";
    }

    private static string EventStatus(string eventType) => eventType.ToLowerInvariant() switch
    {
        "collection.completed" or "payout.completed" => "SUCCESSFUL",
        "collection.processing" or "payout.processing" => "PROCESSING",
        "collection.failed" or "payout.failed" => "FAILED",
        "collection.expired" => "EXPIRED",
        "refund_initiated" => "REFUND_PENDING",
        "refund" => "REFUNDED",
        _ => "PENDING"
    };

    private static CollectionStatus MapCollectionStatus(string eventType, string providerStatus)
    {
        if (eventType.Equals("refund_initiated", StringComparison.OrdinalIgnoreCase))
        {
            return CollectionStatus.RefundPending;
        }

        if (eventType.Equals("refund", StringComparison.OrdinalIgnoreCase))
        {
            return providerStatus.Trim().ToUpperInvariant() switch
            {
                "FAILED" or "REJECTED" => CollectionStatus.RefundFailed,
                "SUCCESSFUL" or "COMPLETED" => CollectionStatus.Refunded,
                _ => CollectionStatus.RefundPending
            };
        }

        return providerStatus.Trim().ToUpperInvariant() switch
        {
            "SUCCESSFUL" or "COMPLETED" => CollectionStatus.Successful,
            "PROCESSING" => CollectionStatus.Processing,
            "FAILED" or "REJECTED" => CollectionStatus.Failed,
            "EXPIRED" => CollectionStatus.Expired,
            "REFUND_PENDING" or "REFUND_INITIATED" => CollectionStatus.RefundPending,
            "REFUNDED" => CollectionStatus.Refunded,
            _ => CollectionStatus.Initiated
        };
    }

    private static PayoutStatus MapPayoutStatus(string eventType, string providerStatus)
    {
        if (eventType.Equals("payout.completed", StringComparison.OrdinalIgnoreCase))
        {
            return PayoutStatus.Successful;
        }

        if (eventType.Equals("payout.failed", StringComparison.OrdinalIgnoreCase))
        {
            return PayoutStatus.Failed;
        }

        return providerStatus.Trim().ToUpperInvariant() switch
        {
            "SUCCESSFUL" or "COMPLETED" => PayoutStatus.Successful,
            "PROCESSING" => PayoutStatus.Processing,
            "FAILED" or "REJECTED" => PayoutStatus.Failed,
            "REVERSED" => PayoutStatus.Reversed,
            _ => PayoutStatus.Initiated
        };
    }

    private static KybStatus MapProviderKybStatus(string providerStatus) =>
        providerStatus.Trim().ToUpperInvariant() switch
        {
            "VERIFIED" => KybStatus.Approved,
            "REJECTED" => KybStatus.Rejected,
            "PROCESSING" => KybStatus.UnderReview,
            "PENDING" => KybStatus.Pending,
            _ => throw new InvalidOperationException(
                $"Unsupported Blaaiz business customer status '{providerStatus}'.")
        };

    private static KycStatus MapProviderKycStatus(string providerStatus) => providerStatus switch
    {
        "VERIFIED" => KycStatus.Approved,
        "REJECTED" => KycStatus.Rejected,
        "PROCESSING" => KycStatus.UnderReview,
        "PENDING" => KycStatus.Pending,
        _ => throw new InvalidOperationException($"Unsupported Blaaiz customer status '{providerStatus}'.")
    };

    private static string ReadRequiredString(
        JsonElement primary,
        JsonElement fallback,
        params string[] names) =>
        ReadOptionalString(primary, fallback, names)
        ?? throw new InvalidOperationException(
            $"Blaaiz webhook payload is missing '{string.Join("' or '", names)}'.");

    private static string? ReadOptionalString(
        JsonElement primary,
        JsonElement fallback,
        params string[] names)
    {
        foreach (var element in EnumerateObjectCandidates(primary, fallback))
        {
            foreach (var name in names)
            {
                if (!element.TryGetProperty(name, out var value))
                {
                    continue;
                }

                if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString();
                }

                if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    return value.GetRawText();
                }
            }
        }

        return null;
    }

    private static string? ReadVirtualBankAccountId(JsonElement primary, JsonElement fallback) =>
        ReadVirtualBankAccountIdentity(primary, fallback, "account ID",
            ["virtual_bank_account_id", "virtual_account_id", "bank_account_id", "account_id", "business_bank_account_id"],
            ["id"]);

    private static string? ReadVirtualBankAccountNumber(JsonElement primary, JsonElement fallback) =>
        ReadVirtualBankAccountIdentity(primary, fallback, "account number",
            ["account_number", "virtual_account_number", "bank_account_number"], ["account_number"], allowNullNested: true);

    private static string? ReadVirtualBankAccountIdentity(JsonElement primary, JsonElement fallback,
        string identityName, string[] flatNames, string[] nestedNames, bool allowNullNested = false)
    {
        string? identity = null;

        void Include(JsonElement element, string propertyName, bool requireString = false)
        {
            if (!element.TryGetProperty(propertyName, out var value))
                return;
            // An IBAN-only account may explicitly omit its optional local number.
            // A supplied receiving-account ID must always be meaningful text.
            if (value.ValueKind == JsonValueKind.Null && (!requireString || allowNullNested)) return;
            if (requireString && (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())))
                throw new InvalidOperationException($"Blaaiz virtual-bank {identityName} must be a nonempty string.");
            // Preserve the existing scalar handling for legacy flat aliases.
            var candidate = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()?.Trim(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => throw new InvalidOperationException($"Blaaiz virtual-bank {identityName} must be a scalar value.")
            };
            if (string.IsNullOrWhiteSpace(candidate)) return;
            if (identity is not null && !string.Equals(identity, candidate, StringComparison.Ordinal))
                throw new InvalidOperationException($"Blaaiz webhook contains conflicting virtual-bank {identityName} values.");
            identity = candidate;
        }

        // Only the explicitly named receiving-account object may supply ownership
        // evidence. Never traverse source_information or add account objects to the
        // generic reader, where their id could be mistaken for a transaction ID.
        foreach (var element in EnumerateObjectCandidates(primary, fallback))
        {
            foreach (var name in flatNames) Include(element, name);
            if (!element.TryGetProperty("virtual_bank_account", out var account) || account.ValueKind == JsonValueKind.Null)
                continue;
            if (account.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Blaaiz virtual_bank_account must be an object.");
            foreach (var name in nestedNames) Include(account, name, requireString: true);
        }

        return identity;
    }

    private static string? ReadTransactionId(
        JsonElement primary,
        JsonElement fallback,
        params string[] names)
    {
        var explicitId = ReadOptionalString(primary, fallback, names);
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            return explicitId;
        }

        if (primary.ValueKind == JsonValueKind.Object &&
            primary.TryGetProperty("id", out var primaryId))
        {
            return primaryId.ValueKind == JsonValueKind.String
                ? primaryId.GetString()
                : primaryId.GetRawText();
        }

        foreach (var element in EnumerateObjectCandidates(primary, fallback))
        {
            if (element.TryGetProperty("transaction", out var transaction) &&
                transaction.ValueKind == JsonValueKind.Object &&
                transaction.TryGetProperty("id", out var id))
            {
                return id.ValueKind == JsonValueKind.String ? id.GetString() : id.GetRawText();
            }
        }

        return null;
    }

    private static decimal? ReadOptionalDecimal(
        JsonElement primary,
        JsonElement fallback,
        params string[] names)
    {
        foreach (var element in EnumerateObjectCandidates(primary, fallback))
        {
            foreach (var name in names)
            {
                if (!element.TryGetProperty(name, out var value))
                {
                    continue;
                }

                if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
                {
                    return number;
                }

                if (value.ValueKind == JsonValueKind.String &&
                    decimal.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out number))
                {
                    return number;
                }
            }
        }

        return null;
    }

    private static decimal? ReadRecipientAmount(JsonElement data)
    {
        foreach (var element in EnumerateObjectCandidates(data, data))
        {
            if (element.TryGetProperty("recipient", out var recipient) &&
                recipient.ValueKind == JsonValueKind.Object)
            {
                return ReadOptionalDecimal(recipient, recipient, "amount");
            }
        }

        return null;
    }

    private static string? ReadRecipientString(JsonElement data, params string[] names)
    {
        foreach (var element in EnumerateObjectCandidates(data, data))
        {
            if (element.TryGetProperty("recipient", out var recipient) &&
                recipient.ValueKind == JsonValueKind.Object)
            {
                return ReadOptionalString(recipient, recipient, names);
            }
        }

        return null;
    }

    private static IEnumerable<JsonElement> EnumerateObjectCandidates(
        JsonElement primary,
        JsonElement fallback)
    {
        foreach (var element in new[] { primary, fallback })
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            yield return element;

            if (element.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                yield return data;

                if (data.TryGetProperty("transaction", out var dataTransaction) &&
                    dataTransaction.ValueKind == JsonValueKind.Object)
                {
                    yield return dataTransaction;
                }
            }

            if (element.TryGetProperty("transaction", out var transaction) &&
                transaction.ValueKind == JsonValueKind.Object)
            {
                yield return transaction;
            }
        }
    }

    private static DateTime? ReadOptionalDateTime(
        JsonElement primary,
        JsonElement fallback,
        params string[] names)
    {
        var value = ReadOptionalString(primary, fallback, names);
        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static void ValidateMoney(
        decimal expectedAmount,
        string expectedCurrency,
        decimal? actualAmount,
        string? actualCurrency)
    {
        if (actualAmount is null || string.IsNullOrWhiteSpace(actualCurrency))
        {
            throw new InvalidOperationException(
                "Successful provider webhook is missing transaction amount or currency.");
        }

        if (!string.Equals(expectedCurrency, actualCurrency, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Provider transaction currency mismatch. Expected {expectedCurrency}, received {actualCurrency}.");
        }

        if (Math.Abs(expectedAmount - actualAmount.Value) > 0.01m)
        {
            throw new InvalidOperationException(
                $"Provider transaction amount mismatch. Expected {expectedAmount}, received {actualAmount.Value}.");
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
