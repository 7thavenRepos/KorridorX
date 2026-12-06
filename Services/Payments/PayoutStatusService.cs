using KorridorX.Models.Enums;
using KorridorX.Models.Payments;
using KorridorX.Services.Transfers;
using KorridorX.Services.BusinessFunding;
using KorridorX.Services.Wallets;
using KorridorX.Data;
using KorridorX.Services.Compliance;
using KorridorX.Models.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Text.Json;
using KorridorX.Models.EmbeddedFinance;
using KorridorX.Services.FinancialCore;
using KorridorX.Services.Treasury;

namespace KorridorX.Services.Payments;

public class PayoutStatusService : IPayoutStatusService
{
    private static readonly IReadOnlyDictionary<PayoutStatus, HashSet<PayoutStatus>> AllowedTransitions =
        new Dictionary<PayoutStatus, HashSet<PayoutStatus>>
        {
            [PayoutStatus.Pending] = [PayoutStatus.Initiated, PayoutStatus.Processing, PayoutStatus.Successful, PayoutStatus.Failed],
            [PayoutStatus.Initiated] = [PayoutStatus.Processing, PayoutStatus.Successful, PayoutStatus.Failed, PayoutStatus.Reversed],
            [PayoutStatus.Processing] = [PayoutStatus.Successful, PayoutStatus.Failed, PayoutStatus.Reversed],
            [PayoutStatus.Failed] = [PayoutStatus.Initiated, PayoutStatus.Processing, PayoutStatus.Successful],
            [PayoutStatus.Successful] = [PayoutStatus.Reversed],
            [PayoutStatus.Reversed] = []
        };

    private readonly ITransferStatusService _transferStatusService;
    private readonly IBusinessFundingService _businessFundingService;
    private readonly IConsumerTransferFundingService _consumerFunding;
    private readonly AppDbContext? _db;
    private readonly IComplianceDailyLimitService _dailyLimits;
    private readonly IFinancialReservationService? _houseReservations;

    public PayoutStatusService(
        ITransferStatusService transferStatusService,
        IBusinessFundingService businessFundingService,
        IConsumerTransferFundingService consumerFunding)
    {
        _transferStatusService = transferStatusService;
        _businessFundingService = businessFundingService;
        _consumerFunding = consumerFunding;
        _dailyLimits = DisabledDailyLimitService.Instance;
    }

    public PayoutStatusService(AppDbContext db, ITransferStatusService transferStatusService,
        IBusinessFundingService businessFundingService, IConsumerTransferFundingService consumerFunding,
        IComplianceDailyLimitService dailyLimits, IFinancialReservationService? houseReservations = null)
        : this(transferStatusService, businessFundingService, consumerFunding)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _dailyLimits = dailyLimits ?? throw new ArgumentNullException(nameof(dailyLimits));
        _houseReservations = houseReservations;
    }

    public bool CanTransition(PayoutStatus currentStatus, PayoutStatus newStatus)
    {
        if (currentStatus == newStatus)
        {
            return true;
        }

        return AllowedTransitions.TryGetValue(currentStatus, out var allowed) &&
               allowed.Contains(newStatus);
    }

    public bool ApplyTransition(
        Payout payout,
        PayoutStatus newStatus,
        PayoutStatusTransitionContext context,
        PayoutAttempt? attempt = null)
    {
        ArgumentNullException.ThrowIfNull(payout);
        if (_db is not null && payout.Purpose == PaymentOperationPurpose.Remittance && payout.TransferId is Guid transferId &&
            newStatus is (PayoutStatus.Successful or PayoutStatus.Failed or PayoutStatus.Reversed))
        {
            var orderId = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
            if (_db.TradeOrders.IgnoreQueryFilters().AsNoTracking().Any(x => x.Id == orderId))
                throw new InvalidOperationException("Linked house payouts require the asynchronous settlement path.");
        }
        if (_dailyLimits.IsEnabled || attempt?.ComplianceDailyLimitReservationId is not null ||
            payout.Attempts.Any(x => x.ComplianceDailyLimitReservationId is not null) ||
            _db is not null && _db.PayoutAttempts.IgnoreQueryFilters().AsNoTracking().Any(x => x.PayoutId == payout.Id && x.ComplianceDailyLimitReservationId != null))
            throw new InvalidOperationException("Budgeted payouts require the atomic asynchronous settlement path.");
        return ApplyTransitionCore(payout, newStatus, context, attempt);
    }

    public async Task<bool> ApplyTransitionAsync(Payout payout, PayoutStatus newStatus,
        PayoutStatusTransitionContext context, PayoutAttempt? attempt = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payout);
        ArgumentNullException.ThrowIfNull(context);
        if (_db is null)
        {
            if (_dailyLimits.IsEnabled || attempt?.ComplianceDailyLimitReservationId is not null ||
                payout.Attempts.Any(x => x.ComplianceDailyLimitReservationId is not null))
                throw new InvalidOperationException("Budgeted payout settlement requires a database-backed service.");
            return ApplyTransitionCore(payout, newStatus, context, attempt);
        }
        var ownsTransaction = _db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction ? await _db.Database.BeginTransactionAsync(ct) : null;
        var active = _db.Database.CurrentTransaction!;
        var savepoint = "payout_settle_" + Guid.NewGuid().ToString("N");
        if (!ownsTransaction) await active.CreateSavepointAsync(savepoint, ct);
        var snapshot = _db.ChangeTracker.Entries().Select(entry => new TrackedSnapshot(entry.Entity,
            entry.State, entry.CurrentValues.Clone(), entry.OriginalValues.Clone())).ToList();
        try
        {
            await LockCapacityContextAsync(payout, attempt, ct);
            // Serialize all outcomes/retries for this payout before deciding which provider attempt owns the result.
            if (payout.TransferId is { } transferId)
                await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Transfers\" WHERE \"Id\" = {transferId} FOR UPDATE", ct);
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payout.Id} FOR UPDATE", ct);
            if (_db.Entry(payout).State == EntityState.Unchanged) await _db.Entry(payout).ReloadAsync(ct);
            if (payout.Transfer is not null && _db.Entry(payout.Transfer).State == EntityState.Unchanged)
                await _db.Entry(payout.Transfer).ReloadAsync(ct);
            if (attempt is not null && _db.Entry(attempt).State == EntityState.Unchanged) await _db.Entry(attempt).ReloadAsync(ct);
            if (attempt is not null && attempt.PayoutId != payout.Id)
                throw new InvalidOperationException("The provider attempt does not belong to this payout.");

            var budgeted = attempt?.ComplianceDailyLimitReservationId is not null ||
                await _db.PayoutAttempts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.PayoutId == payout.Id && x.ComplianceDailyLimitReservationId != null, ct);
            var remittance = payout.Purpose == PaymentOperationPurpose.Remittance;
            var standalone = payout.Purpose == PaymentOperationPurpose.Withdrawal && payout.ContextEntityType == nameof(BusinessCustomer) &&
                payout.ContextEntityId is not null;
            var budgetedDomain = remittance || standalone;
            var terminal = newStatus is PayoutStatus.Successful or PayoutStatus.Failed or PayoutStatus.Reversed;
            if (budgetedDomain && (_dailyLimits.IsEnabled || budgeted) && attempt is null)
                throw new InvalidOperationException("The exact payout attempt is required for compliance settlement.");
            if (budgetedDomain && terminal && (_dailyLimits.IsEnabled || budgeted) && !context.IsAuthoritativeProviderOutcome)
                throw new InvalidOperationException("A confirmed provider outcome is required for compliance settlement.");
            if (attempt?.ProviderResponseId is { Length: > 0 } previousId && context.ProviderPayoutId is { Length: > 0 } observedId &&
                !string.Equals(previousId, observedId, StringComparison.Ordinal))
                throw new InvalidOperationException("The result belongs to a different provider attempt.");
            if (attempt?.Status == ProviderRequestStatus.Successful && newStatus == PayoutStatus.Failed)
                throw new InvalidOperationException("A failed outcome contradicts an already successful provider attempt and requires review.");

            var latestId = attempt is null ? (Guid?)null : await _db.PayoutAttempts.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.PayoutId == payout.Id).OrderByDescending(x => x.AttemptedAt).ThenByDescending(x => x.Id)
                .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
            var superseded = attempt is not null && latestId.HasValue && latestId != attempt.Id;
            var transitionAllowed = CanTransition(payout.Status, newStatus);
            var mayRestoreReleasedExecution = budgetedDomain && context.IsAuthoritativeProviderOutcome && budgeted &&
                newStatus is PayoutStatus.Successful or PayoutStatus.Reversed;
            if (!superseded && !transitionAllowed && !mayRestoreReleasedExecution)
                throw new InvalidOperationException($"Payout cannot move from '{payout.Status}' to '{newStatus}'.");

            var requiresReview = superseded && newStatus is PayoutStatus.Successful or PayoutStatus.Reversed;
            if (budgetedDomain && terminal && (budgeted || _dailyLimits.IsEnabled))
            {
                var receipt = attempt?.ComplianceDailyLimitReservationId
                    ?? throw new InvalidOperationException("The payout attempt has no accepted daily-capacity receipt.");
                var binding = await _db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == receipt, ct);
                var expectedType = remittance ? ComplianceDailyLimitOperationType.Transfer : ComplianceDailyLimitOperationType.EmbeddedPayout;
                var expectedOperation = remittance ? payout.TransferId : payout.Id;
                var expectedPrincipal = remittance ? payout.Transfer?.SourceAmount : payout.Amount;
                var expectedCurrency = remittance ? payout.Transfer?.SourceCurrencyCode : payout.CurrencyCode;
                if (binding is null || binding.OperationType != expectedType || binding.OperationId != expectedOperation ||
                    binding.SourcePrincipal != expectedPrincipal ||
                    !string.Equals(binding.SourceCurrencyCode, expectedCurrency, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The payout attempt capacity receipt does not match its transfer.");
                var usage = await _db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == binding.UsageId, ct);
                ComplianceDailyLimitSubjectKey expectedSubject;
                if (remittance) expectedSubject = ComplianceDailyLimitTransferPolicy.Subject(payout.Transfer!);
                else
                {
                    var tenant = await _db.BusinessCustomers.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == payout.ContextEntityId)
                        .Select(x => (Guid?)x.BusinessProfileId).SingleOrDefaultAsync(ct)
                        ?? throw new InvalidOperationException("The embedded payout customer relationship requires review.");
                    expectedSubject = new(ComplianceDailyLimitSubjectType.BusinessCustomer, payout.ContextEntityId!.Value, tenant);
                }
                if (usage.SubjectType != expectedSubject.SubjectType || usage.SubjectId != expectedSubject.SubjectId ||
                    usage.TenantBusinessProfileId != expectedSubject.TenantBusinessProfileId)
                    throw new InvalidOperationException("The payout attempt capacity receipt belongs to a different financial subject.");
                if (newStatus is PayoutStatus.Successful or PayoutStatus.Reversed)
                {
                    var consumed = await _dailyLimits.ConsumeAsync(receipt, context.ChangedByUserId, ct);
                    requiresReview |= consumed.RequiresOperationalReview;
                }
                else await _dailyLimits.ReleaseAsync(receipt, "The provider confirmed that the payout failed before execution.", context.ChangedByUserId, ct);
            }
            if (!superseded && !transitionAllowed && !requiresReview)
                throw new InvalidOperationException($"Payout cannot move from '{payout.Status}' to '{newStatus}'.");
            bool changed;
            if (superseded || requiresReview)
            {
                // A prior provider attempt can update its own evidence/capacity, never the current retry's wallet or transfer.
                ApplyAttemptDetails(attempt, newStatus, context);
                changed = false;
            }
            else
            {
                if (context.IsAuthoritativeProviderOutcome && payout.Transfer is { } transfer &&
                    transfer.IsOperationalHold && transfer.OperationalHoldReason == CanonicalPayoutOutcomePolicy.UnknownHoldReason)
                {
                    transfer.IsOperationalHold = false;
                    transfer.OperationalHoldReason = null;
                }
                changed = ApplyTransitionCore(payout, newStatus, context, attempt);
                if (terminal && remittance && payout.TransferId is Guid houseTransferId)
                    await ApplyHouseAccountingAsync(payout, houseTransferId, context, attempt, ct);
            }

            if (requiresReview)
            {
                if (payout.Transfer is not null)
                {
                    payout.Transfer.IsOperationalHold = true;
                    payout.Transfer.OperationalHoldReason = "A prior payout outcome requires operations review before further money movement.";
                }
                var receiptId = attempt?.ComplianceDailyLimitReservationId;
                _db.AuditLogs.Add(new AuditLog
                {
                    UserId = context.ChangedByUserId, Category = "Compliance", Action = "PAYOUT_PRIOR_ATTEMPT_OUTCOME_REVIEW",
                    EntityName = nameof(Payout), EntityId = payout.Id.ToString("D"),
                    MetadataJson = JsonSerializer.Serialize(new { AttemptId = attempt?.Id, ReservationId = receiptId, Outcome = newStatus.ToString() })
                });
            }
            if (ownsTransaction)
            {
                await _db.SaveChangesAsync(ct);
                await transaction!.CommitAsync(ct);
            }
            else await active.ReleaseSavepointAsync(savepoint, ct);
            return changed;
        }
        catch
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            else await active.RollbackToSavepointAsync(savepoint, CancellationToken.None);
            RestoreSnapshot(snapshot);
            throw;
        }
    }

    // The existing transfer/payout locks are already held. Ordinary payouts are
    // unchanged. If a linked house trade exists, preserve the authoritative
    // customer outcome, then join its transaction for verified accounting.
    // An accounting validation failure must not suppress the provider outcome
    // or the customer refund. Roll back only the accounting sub-operation and
    // retain a durable operations hold and audit for treasury reconciliation.
    private async Task ApplyHouseAccountingAsync(Payout payout, Guid transferId,
        PayoutStatusTransitionContext context, PayoutAttempt? attempt, CancellationToken ct)
    {
        var orderId = HouseSendOrderStagingService.OrderIdForTransfer(transferId);
        if (!await _db!.TradeOrders.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == orderId, ct)) return;
        // Save the status, exact attempt and customer wallet postings first,
        // still inside the caller's transaction. No external submission here.
        await _db.SaveChangesAsync(ct);
        var active = _db.Database.CurrentTransaction!;
        var savepoint = "house_accounting_" + Guid.NewGuid().ToString("N");
        var snapshot = _db.ChangeTracker.Entries().Select(entry => new TrackedSnapshot(entry.Entity,
            entry.State, entry.CurrentValues.Clone(), entry.OriginalValues.Clone())).ToList();
        var outcome = "UnverifiedProviderOutcome";
        if (context.IsAuthoritativeProviderOutcome && attempt is not null && _houseReservations is not null &&
            attempt.PayoutId == payout.Id && !string.IsNullOrWhiteSpace(payout.ProviderPayoutId) &&
            string.Equals(attempt.ProviderResponseId, payout.ProviderPayoutId, StringComparison.Ordinal) &&
            await _db.PayoutAttempts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == attempt.Id &&
                x.PayoutId == payout.Id && !x.IsDeleted, ct))
        {
            await active.CreateSavepointAsync(savepoint, ct);
            try
            {
                var recovery = await HouseSendTreasuryAccountingService.RecoverInTransactionAsync(
                    _db, _houseReservations, transferId, payout.Id, ct);
                outcome = recovery.Outcome;
                await active.ReleaseSavepointAsync(savepoint, ct);
            }
            catch (InvalidOperationException)
            {
                await active.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                RestoreSnapshot(snapshot);
                await active.ReleaseSavepointAsync(savepoint, ct);
                outcome = "HouseAccountingValidationReview";
            }
        }
        if (outcome is "NoExchangeExposure" or "PrincipalPostedResidualHeld" or "PrincipalAlreadyPostedResidualHeld") return;
        // Includes partial/failed/reversed orders, insufficient compensation
        // funds, missing evidence and destination-return review. Never claim
        // provider cash has returned or authorize another payout.
        if (payout.Transfer is { } transfer)
        {
            if (!transfer.IsOperationalHold)
            {
                transfer.IsOperationalHold = true;
                transfer.OperationalHoldReason = "Linked house trade requires treasury reconciliation before further money movement.";
            }
        }
        var id = payout.Id.ToString("D");
        var metadata = JsonSerializer.Serialize(new { Outcome = outcome, TransferId = transferId });
        if (!await _db.AuditLogs.AsNoTracking().AnyAsync(x => x.Category == "Treasury" &&
            x.Action == "HOUSE_SEND_ACCOUNTING_REVIEW" && x.EntityName == nameof(Payout) && x.EntityId == id &&
            x.MetadataJson == metadata, ct))
            _db.AuditLogs.Add(new AuditLog
            {
                UserId = context.ChangedByUserId, Category = "Treasury", Action = "HOUSE_SEND_ACCOUNTING_REVIEW",
                EntityName = nameof(Payout), EntityId = id, MetadataJson = metadata
            });
        await _db.SaveChangesAsync(ct);
    }

    private async Task LockCapacityContextAsync(Payout payout, PayoutAttempt? attempt, CancellationToken ct)
    {
        if (!_dailyLimits.IsEnabled && attempt?.ComplianceDailyLimitReservationId is null &&
            !await _db!.PayoutAttempts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.PayoutId == payout.Id && x.ComplianceDailyLimitReservationId != null, ct)) return;
        if (payout.Purpose == PaymentOperationPurpose.Remittance && payout.Transfer is { } transfer)
            await _dailyLimits.FindReservationAsync(ComplianceDailyLimitOperationType.Transfer, transfer.Id,
                ComplianceDailyLimitTransferPolicy.Subject(transfer), transfer.SourceCurrencyCode, transfer.SourceAmount, ct);
        else if (payout.Purpose == PaymentOperationPurpose.Withdrawal && payout.ContextEntityType == nameof(BusinessCustomer) && payout.ContextEntityId is { } customerId)
        {
            var tenant = await _db!.BusinessCustomers.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == customerId)
                .Select(x => (Guid?)x.BusinessProfileId).SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("The embedded payout financial subject requires review.");
            await _dailyLimits.FindReservationAsync(ComplianceDailyLimitOperationType.EmbeddedPayout, payout.Id,
                new(ComplianceDailyLimitSubjectType.BusinessCustomer, customerId, tenant), payout.CurrencyCode, payout.Amount, ct);
        }
    }

    private void RestoreSnapshot(IReadOnlyList<TrackedSnapshot> snapshot)
    {
        var originals = snapshot.Select(x => x.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var entry in _db!.ChangeTracker.Entries().ToList())
            if (!originals.Contains(entry.Entity)) entry.State = EntityState.Detached;
        foreach (var saved in snapshot)
        {
            var entry = _db.Entry(saved.Entity);
            entry.CurrentValues.SetValues(saved.Values);
            entry.OriginalValues.SetValues(saved.Originals);
            entry.State = saved.State;
        }
    }

    private sealed record TrackedSnapshot(object Entity, EntityState State,
        Microsoft.EntityFrameworkCore.ChangeTracking.PropertyValues Values,
        Microsoft.EntityFrameworkCore.ChangeTracking.PropertyValues Originals);

    private bool ApplyTransitionCore(Payout payout, PayoutStatus newStatus,
        PayoutStatusTransitionContext context, PayoutAttempt? attempt)
    {
        ArgumentNullException.ThrowIfNull(payout);
        ArgumentNullException.ThrowIfNull(context);

        ApplyProviderDetails(payout, context);
        ApplyAttemptDetails(attempt, newStatus, context);

        if (payout.Status == newStatus)
        {
            return false;
        }

        if (!CanTransition(payout.Status, newStatus))
        {
            throw new InvalidOperationException(
                $"Payout cannot move from '{payout.Status}' to '{newStatus}'.");
        }

        var now = context.OccurredAt ?? DateTime.UtcNow;
        var reason = NormalizeOptional(context.Reason, 1000);

        payout.Status = newStatus;
        payout.LastUpdatedAt = now;
        payout.LastUpdatedByUserId = context.ChangedByUserId;

        ApplyPayoutTimestamp(payout, newStatus, reason, now);
        ApplyTransferEffect(payout, newStatus, context, reason, now);

        return true;
    }

    private void ApplyTransferEffect(
        Payout payout,
        PayoutStatus newStatus,
        PayoutStatusTransitionContext context,
        string? reason,
        DateTime occurredAt)
    {
        if (payout.Purpose != PaymentOperationPurpose.Remittance)
        {
            return;
        }

        var transfer = payout.Transfer
            ?? throw new InvalidOperationException("Remittance payout is missing its transfer.");
        var source = string.IsNullOrWhiteSpace(context.Source) ? "System" : context.Source.Trim();

        if (newStatus is PayoutStatus.Initiated or PayoutStatus.Processing)
        {
            if (transfer.Status == TransferStatus.PaymentReceived)
            {
                _transferStatusService.ApplyTransition(
                    transfer,
                    TransferStatus.Processing,
                    new TransferStatusTransitionContext(
                        source,
                        "Transfer funding has been confirmed and payout processing has started.",
                        context.ChangedByUserId,
                        MetadataJson: context.MetadataJson,
                        OccurredAt: occurredAt));
            }

            if (transfer.Status == TransferStatus.Processing)
            {
                _transferStatusService.ApplyTransition(
                    transfer,
                    TransferStatus.PayoutInitiated,
                    new TransferStatusTransitionContext(
                        source,
                        "We are sending money to your recipient.",
                        context.ChangedByUserId,
                        EventType: "PAYOUT_INITIATED",
                        Title: "Sending money",
                        Description: "We are sending money to your recipient.",
                        MetadataJson: context.MetadataJson,
                        OccurredAt: occurredAt));
            }

            return;
        }

        if (newStatus == PayoutStatus.Successful)
        {
            if (transfer.Status == TransferStatus.PaymentReceived)
            {
                _transferStatusService.ApplyTransition(
                    transfer,
                    TransferStatus.Processing,
                    new TransferStatusTransitionContext(
                        source,
                        "Transfer processing started.",
                        context.ChangedByUserId,
                        MetadataJson: context.MetadataJson,
                        OccurredAt: occurredAt));
            }

            if (transfer.Status == TransferStatus.Processing)
            {
                _transferStatusService.ApplyTransition(
                    transfer,
                    TransferStatus.PayoutInitiated,
                    new TransferStatusTransitionContext(
                        source,
                        "Recipient payout was initiated.",
                        context.ChangedByUserId,
                        MetadataJson: context.MetadataJson,
                        OccurredAt: occurredAt));
            }

            if (transfer.Status == TransferStatus.PayoutInitiated)
            {
                _transferStatusService.ApplyTransition(
                    transfer,
                    TransferStatus.PayoutCompleted,
                    new TransferStatusTransitionContext(
                        source,
                        "Recipient payout completed successfully.",
                        context.ChangedByUserId,
                        EventType: "PAYOUT_COMPLETED",
                        Title: "Recipient paid",
                        Description: "The recipient has been paid successfully.",
                        MetadataJson: context.MetadataJson,
                        OccurredAt: occurredAt));
            }

            if (transfer.Status == TransferStatus.PayoutCompleted)
            {
                _transferStatusService.ApplyTransition(
                    transfer,
                    TransferStatus.Completed,
                    new TransferStatusTransitionContext(
                        source,
                        "Transfer completed successfully.",
                        context.ChangedByUserId,
                        EventType: "TRANSFER_COMPLETED",
                        Title: "Transfer completed",
                        Description: "The recipient has received the transfer.",
                        MetadataJson: context.MetadataJson,
                        OccurredAt: occurredAt));
            }

            _businessFundingService.CaptureTransferReservation(
                transfer,
                context.ChangedByUserId,
                source);
            _consumerFunding.CaptureTransferReservation(
                transfer,
                context.ChangedByUserId,
                source);

            return;
        }

        if (newStatus is PayoutStatus.Failed or PayoutStatus.Reversed)
        {
            var consumerWalletRestored = _consumerFunding.ReleaseTransferReservation(
                transfer,
                "Your transfer could not be completed.",
                context.ChangedByUserId,
                source);

            if (consumerWalletRestored)
            {
                if (_transferStatusService.CanTransition(transfer.Status, TransferStatus.Failed))
                {
                    _transferStatusService.ApplyTransition(
                        transfer,
                        TransferStatus.Failed,
                        new TransferStatusTransitionContext(
                            source,
                            "The transfer could not be completed. Your reserved funds were returned to your wallet.",
                            context.ChangedByUserId,
                            EventType: newStatus == PayoutStatus.Reversed ? "PAYOUT_REVERSED_WALLET_RESTORED" : "PAYOUT_FAILED_WALLET_RESTORED",
                            Title: "Funds returned to wallet",
                            Description: "The payout could not be completed and the reserved funds are available in your wallet again.",
                            MetadataJson: context.MetadataJson,
                            OccurredAt: occurredAt));
                }
                else
                {
                    if (_transferStatusService.CanTransition(transfer.Status, TransferStatus.RefundPending))
                    {
                        _transferStatusService.ApplyTransition(
                            transfer,
                            TransferStatus.RefundPending,
                            new TransferStatusTransitionContext(
                                source,
                                "The payout was reversed and wallet restoration is being recorded.",
                                context.ChangedByUserId,
                                MetadataJson: context.MetadataJson,
                                OccurredAt: occurredAt));
                    }

                    if (_transferStatusService.CanTransition(transfer.Status, TransferStatus.Refunded))
                    {
                        _transferStatusService.ApplyTransition(
                            transfer,
                            TransferStatus.Refunded,
                            new TransferStatusTransitionContext(
                                source,
                                "The reversed payout amount was restored to the consumer wallet.",
                                context.ChangedByUserId,
                                EventType: "WALLET_FUNDS_RESTORED",
                                Title: "Funds returned to wallet",
                                Description: "The transfer amount has been restored to your wallet.",
                                MetadataJson: context.MetadataJson,
                                OccurredAt: occurredAt));
                    }
                }

                return;
            }

            if (_transferStatusService.CanTransition(transfer.Status, TransferStatus.RefundPending))
            {
                _transferStatusService.ApplyTransition(
                    transfer,
                    TransferStatus.RefundPending,
                    new TransferStatusTransitionContext(
                        source,
                        reason ?? "Recipient payout could not be completed and the transfer requires a refund.",
                        context.ChangedByUserId,
                        EventType: newStatus == PayoutStatus.Reversed ? "PAYOUT_REVERSED" : "PAYOUT_FAILED",
                        Title: newStatus == PayoutStatus.Reversed ? "Payout reversed" : "Payout failed",
                        Description: "The payout could not be completed. A refund review is required.",
                        MetadataJson: context.MetadataJson,
                        OccurredAt: occurredAt));
            }

            _businessFundingService.ReleaseTransferReservation(
                transfer,
                "Your transfer could not be completed.",
                context.ChangedByUserId,
                source);
        }
    }

    private static void ApplyPayoutTimestamp(
        Payout payout,
        PayoutStatus status,
        string? reason,
        DateTime occurredAt)
    {
        switch (status)
        {
            case PayoutStatus.Initiated:
            case PayoutStatus.Processing:
                payout.InitiatedAt ??= occurredAt;
                payout.FailedAt = null;
                payout.FailureReason = null;
                break;

            case PayoutStatus.Successful:
                payout.InitiatedAt ??= occurredAt;
                payout.CompletedAt ??= occurredAt;
                payout.FailedAt = null;
                payout.FailureReason = null;
                break;

            case PayoutStatus.Failed:
                payout.FailedAt = occurredAt;
                payout.FailureReason = reason ?? "Payout failed.";
                break;

            case PayoutStatus.Reversed:
                payout.ReversedAt = occurredAt;
                payout.FailureReason = reason ?? "Payout was reversed.";
                break;
        }
    }

    private static void ApplyProviderDetails(Payout payout, PayoutStatusTransitionContext context)
    {
        payout.ProviderPayoutId = NormalizeOptional(context.ProviderPayoutId ?? payout.ProviderPayoutId, 150);
        payout.ProviderReference = NormalizeOptional(context.ProviderReference ?? payout.ProviderReference, 150);
        payout.InteracQuestion = NormalizeOptional(context.InteracQuestion ?? payout.InteracQuestion, 500);
        payout.InteracAnswer = NormalizeOptional(context.InteracAnswer ?? payout.InteracAnswer, 500);
    }

    private static void ApplyAttemptDetails(
        PayoutAttempt? attempt,
        PayoutStatus newStatus,
        PayoutStatusTransitionContext context)
    {
        if (attempt is null)
        {
            return;
        }

        attempt.ProviderRequestId = NormalizeOptional(context.ProviderRequestId ?? attempt.ProviderRequestId, 150);
        attempt.ProviderResponseId = NormalizeOptional(context.ProviderResponseId ?? attempt.ProviderResponseId, 150);
        attempt.RequestPayloadJson = context.RequestPayloadJson ?? attempt.RequestPayloadJson;
        attempt.ResponsePayloadJson = context.ResponsePayloadJson ?? attempt.ResponsePayloadJson;
        attempt.LastUpdatedAt = context.OccurredAt ?? DateTime.UtcNow;

        attempt.Status = newStatus switch
        {
            PayoutStatus.Successful => ProviderRequestStatus.Successful,
            PayoutStatus.Failed or PayoutStatus.Reversed => ProviderRequestStatus.Failed,
            _ => ProviderRequestStatus.Pending
        };

        attempt.ErrorMessage = attempt.Status == ProviderRequestStatus.Failed
            ? NormalizeOptional(context.Reason, 1000)
            : null;
    }

    private static string? NormalizeOptional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }
}
