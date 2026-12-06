using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Services.FinancialCore;
using KorridorX.Services.Marketplace;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace KorridorX.Services.Treasury;

public sealed record HouseSendRoutingResult(string Outcome, HouseSendOrderRecoveryResult? Recovery = null,
    bool Interrupted = false)
{
    // A route result is not a provider payout authorization. Only a verified closed
    // order with no exposure can be considered unused; a new payout still requires
    // the existing dispatch claim and provider checks.
    public bool HasVerifiedNoExposure => Recovery?.HasVerifiedNoExposure == true;
    public bool PayoutAuthorized => false;
}

// D1C1: internal application service, deliberately not registered in DI and not
// called from the payout dispatcher yet. Pinned payout wallet handoff, treasury
// accounting and feature activation remain a separate financial gate.
public sealed class HouseSendRoutingCoordinator(AppDbContext db,
    HouseSendExecutionAssessmentService assessmentService, IFinancialReservationService reservations,
    IMarketplaceMatchingEngine matching, IMarketplaceOrderService orders,
    ILogger<HouseSendRoutingCoordinator> logger)
{
    public Task<HouseSendRoutingResult> ExecuteAsync(Guid transferId, string expectedPayoutWalletId,
        decimal estimatedAdditionalCost, decimal minimumBenefit, decimal payoutFeeAllowance,
        CancellationToken ct = default) => ExecuteCoreAsync(transferId,
            () => assessmentService.AssessAsync(transferId, expectedPayoutWalletId,
                estimatedAdditionalCost, minimumBenefit, payoutFeeAllowance, ct), ct);

    // For the future dispatcher: the exact persisted payout and pin must be
    // supplied, never invented. This does not authorize provider submission.
    public Task<HouseSendRoutingResult> ExecutePinnedAsync(Guid transferId, Guid payoutId,
        string expectedPayoutWalletId, string environment, string connectionKey,
        decimal estimatedAdditionalCost, decimal minimumBenefit, decimal payoutFeeAllowance,
        CancellationToken ct = default) => ExecuteCoreAsync(transferId,
            () => assessmentService.AssessPinnedAsync(transferId, payoutId, expectedPayoutWalletId,
                environment, connectionKey, estimatedAdditionalCost, minimumBenefit, payoutFeeAllowance, ct), ct);

    private async Task<HouseSendRoutingResult> ExecuteCoreAsync(Guid transferId,
        Func<Task<HouseSendExecutionAssessment>> assess, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.Entries().Any())
            throw new InvalidOperationException("A fresh database scope is required for house routing.");
        var existing = await HouseSendOrderRecoveryService.InspectAsync(db, transferId, ct);
        if (existing.Outcome != "NoOrder") return new("ExistingOrderOrTransferState", existing);

        var assessment = await assess();
        if (assessment.Outcome != "CurrentChecksPassed")
            return new(assessment.Outcome, await HouseSendOrderRecoveryService.InspectAsync(db, transferId, ct));

        HouseSendOrderStageResult staged;
        try
        {
            staged = await HouseSendOrderStagingService.StageAssessedAsync(db, reservations, transferId, assessment, ct);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            // The transaction could have committed before a connection failure. Never
            // create or match another order here; recover the durable ID instead.
            logger.LogWarning("House Send staging interrupted for {TransferId}; inspect before retry.", transferId);
            return await RecoverAsync(transferId, "StagingInterrupted", true);
        }
        if (!staged.Created || staged.OrderId is not Guid orderId)
            return await RecoverAsync(transferId, staged.Outcome, false);

        var interrupted = false;
        try { await matching.MatchOrderAsync(orderId, ct); }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            interrupted = true;
            logger.LogWarning("House Send match interrupted for {TransferId}; existing matches require recovery.", transferId);
        }
        finally
        {
            // Only the creator closes its remainder; replay is strictly inspection-only.
            // Preserve funds committed to unsettled matches using the existing cancel API.
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                db.ChangeTracker.Clear();
                var status = await db.TradeOrders.AsNoTracking().Where(x => x.Id == orderId && !x.IsDeleted)
                    .Select(x => (TradeOrderStatus?)x.Status).SingleOrDefaultAsync(cleanup.Token);
                if (status is TradeOrderStatus.Open or TradeOrderStatus.PartiallyFilled)
                    await orders.CancelOrderForOwnerAsync(FinancialAccountOwnerType.Treasury,
                        HouseAccountProvisioningRules.TreasuryOwnerId, null, orderId, cleanup.Token);
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                interrupted = true;
                logger.LogWarning("House Send remainder requires expiry maintenance: {TransferId}.", transferId);
            }
        }
        return await RecoverAsync(transferId, "HouseOrderProcessed", interrupted);
    }

    private async Task<HouseSendRoutingResult> RecoverAsync(Guid transferId, string outcome, bool interrupted)
    {
        try
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            db.ChangeTracker.Clear();
            var state = await HouseSendOrderRecoveryService.InspectAsync(db, transferId, recovery.Token);
            return new(outcome, state, interrupted);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            logger.LogWarning("House Send recovery unavailable for {TransferId}; no fallback authorization.", transferId);
            return new("RecoveryUnavailable", null, true);
        }
    }

    private static bool IsRecoverable(Exception ex) => ex is DbUpdateException or NpgsqlException or
        InvalidOperationException or OperationCanceledException or TimeoutException or IOException;
}
