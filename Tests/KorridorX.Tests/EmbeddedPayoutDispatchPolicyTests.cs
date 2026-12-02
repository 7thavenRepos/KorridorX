using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.EmbeddedFinance;
using KorridorX.Models.Enums;
using KorridorX.Models.Payments;
using KorridorX.Services.EmbeddedFinance;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace KorridorX.Tests;

public sealed class EmbeddedPayoutDispatchPolicyTests
{
    [Theory]
    [InlineData(ProviderRequestStatus.Pending)]
    [InlineData(ProviderRequestStatus.Failed)]
    [InlineData(ProviderRequestStatus.Successful)]
    public async Task Any_durable_attempt_prevents_another_provider_submission(ProviderRequestStatus status)
    {
        await using var db = Database();
        var payout = Payout();
        var receipt = Receipt(payout);
        payout.Attempts.Add(new PayoutAttempt
        {
            PayoutId = payout.Id, ComplianceDailyLimitReservationId = receipt.Id,
            Status = status, ErrorMessage = "Previous provider outcome requires reconciliation."
        });
        db.Payouts.Add(payout); db.ComplianceDailyLimitReservations.Add(receipt);
        await db.SaveChangesAsync();

        // No external collaborator is available in this guard scenario. The
        // public call must return before reading wallets or reaching provider I/O.
        Assert.False(await Dispatcher(db).DispatchAsync(payout.Id));
        Assert.Equal(1, await db.PayoutAttempts.CountAsync());
        Assert.Equal(ComplianceDailyLimitReservationStatus.Reserved,
            (await db.ComplianceDailyLimitReservations.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(0, await db.FinancialReservations.CountAsync());
    }

    [Fact]
    public async Task Legacy_pending_payout_without_receipt_is_never_picked_up_by_new_worker()
    {
        await using var db = Database();
        var payout = Payout();
        db.Payouts.Add(payout);
        await db.SaveChangesAsync();
        Assert.False(await Dispatcher(db).DispatchAsync(payout.Id));
        Assert.Equal(0, await Dispatcher(db).DispatchPendingAsync(10));
        Assert.Equal(0, await db.PayoutAttempts.CountAsync());
    }

    [Theory]
    [InlineData(ComplianceDailyLimitReservationStatus.Consumed)]
    [InlineData(ComplianceDailyLimitReservationStatus.Released)]
    public async Task Nonreserved_capacity_cannot_authorize_a_fresh_provider_attempt(ComplianceDailyLimitReservationStatus status)
    {
        await using var db = Database();
        var payout = Payout();
        var receipt = Receipt(payout);
        receipt.Status = status;
        db.Payouts.Add(payout); db.ComplianceDailyLimitReservations.Add(receipt);
        await db.SaveChangesAsync();
        Assert.False(await Dispatcher(db).DispatchAsync(payout.Id));
        Assert.Equal(0, await Dispatcher(db).DispatchPendingAsync(10));
        Assert.Equal(0, await db.PayoutAttempts.CountAsync());
    }

    [Fact]
    public async Task Review_flagged_receipt_never_enters_background_dispatch()
    {
        await using var db = Database();
        var payout = Payout();
        var receipt = Receipt(payout);
        receipt.RequiresOperationalReview = true;
        db.Payouts.Add(payout); db.ComplianceDailyLimitReservations.Add(receipt);
        await db.SaveChangesAsync();
        Assert.False(await Dispatcher(db).DispatchAsync(payout.Id));
        Assert.Equal(0, await Dispatcher(db).DispatchPendingAsync(10));
    }

    private static AppDbContext Database() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static EmbeddedFinancePayoutDispatcher Dispatcher(AppDbContext db) =>
        new(db, null!, null!, null!, null!, null!);

    private static Payout Payout() => new()
    {
        Purpose = PaymentOperationPurpose.Withdrawal, ContextEntityType = nameof(BusinessCustomer),
        ContextEntityId = Guid.NewGuid(), FinancialAccountId = Guid.NewGuid(),
        RelatedEntityType = "BusinessBeneficiaryBankAccount", RelatedEntityId = Guid.NewGuid(),
        Reference = "fixture-external-reference", CurrencyCode = "CAD", Amount = 10m,
        PaymentMethod = PaymentMethod.Interac, Status = PayoutStatus.Pending
    };

    private static ComplianceDailyLimitReservation Receipt(Payout payout) => new()
    {
        UsageId = Guid.NewGuid(), PolicyVersionId = Guid.NewGuid(),
        OperationType = ComplianceDailyLimitOperationType.EmbeddedPayout, OperationId = payout.Id,
        SourceCurrencyCode = "CAD", SourcePrincipal = 10m, ReferenceCurrencyCode = "CAD",
        ReferenceAmount = 10m, FxRate = 1m, FxRateSource = "IDENTITY",
        AcceptedAtUtc = DateTime.UtcNow, Status = ComplianceDailyLimitReservationStatus.Reserved
    };
}
