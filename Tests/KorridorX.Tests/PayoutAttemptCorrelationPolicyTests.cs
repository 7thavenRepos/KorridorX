using KorridorX.Models.Payments;
using KorridorX.Services.Payments;

namespace KorridorX.Tests;

public sealed class PayoutAttemptCorrelationPolicyTests
{
    [Fact]
    public void DelayedOldResult_SelectsOldReceiptRatherThanLatestRetry()
    {
        var (payout, old, fresh) = Retry();
        Assert.Same(old, PayoutAttemptCorrelationPolicy.Resolve(payout, "provider-old", null));
        Assert.Same(fresh, PayoutAttemptCorrelationPolicy.Resolve(payout, "provider-new", null));
        Assert.False(PayoutAttemptCorrelationPolicy.IsCurrentProviderResult(payout, old, "provider-old"));
        Assert.True(PayoutAttemptCorrelationPolicy.IsCurrentProviderResult(payout, fresh, "provider-new"));
    }

    [Fact]
    public void CurrentReference_ResolvesItsActualBoundProviderId()
    {
        var (payout, _, fresh) = Retry();
        Assert.Same(fresh, PayoutAttemptCorrelationPolicy.Resolve(payout, null, "reference-new"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("provider-unrelated", null)]
    [InlineData(null, "reference-old")]
    public void BudgetedResultWithoutExactAttempt_FailsClosed(string? id, string? reference)
    {
        var (payout, _, _) = Retry();
        Assert.Throws<InvalidOperationException>(() => PayoutAttemptCorrelationPolicy.Resolve(payout, id, reference));
    }

    [Fact]
    public void DuplicateProviderBinding_IsAmbiguous()
    {
        var (payout, old, fresh) = Retry();
        fresh.ProviderResponseId = old.ProviderResponseId;
        Assert.Throws<InvalidOperationException>(() => PayoutAttemptCorrelationPolicy.Resolve(payout, old.ProviderResponseId, null));
    }

    [Fact]
    public void RetainedBudgetHistory_StillPreventsLatestFallback()
    {
        var (payout, old, fresh) = Retry();
        old.IsDeleted = true; fresh.IsDeleted = true;
        Assert.Throws<InvalidOperationException>(() => PayoutAttemptCorrelationPolicy.Resolve(payout, "provider-old", null));
    }

    [Fact]
    public void UnbudgetedLegacyResult_KeepsLatestCompatibility()
    {
        var (payout, old, fresh) = Retry();
        old.ComplianceDailyLimitReservationId = null; fresh.ComplianceDailyLimitReservationId = null;
        Assert.Same(fresh, PayoutAttemptCorrelationPolicy.Resolve(payout, "legacy-unknown", null));
    }

    [Fact]
    public void OldResult_CannotPopulateAnUnidentifiedNewRetrySnapshot()
    {
        var (payout, old, fresh) = Retry();
        payout.ProviderPayoutId = null;
        fresh.ProviderResponseId = null;
        Assert.False(PayoutAttemptCorrelationPolicy.IsCurrentProviderResult(payout, old, "provider-old"));
        Assert.True(PayoutAttemptCorrelationPolicy.IsCurrentProviderResult(payout, fresh, "provider-new"));
    }

    private static (Payout Payout, PayoutAttempt Old, PayoutAttempt Fresh) Retry()
    {
        var payout = new Payout { ProviderPayoutId = "provider-new", ProviderReference = "reference-new" };
        var old = new PayoutAttempt { PayoutId = payout.Id, ProviderResponseId = "provider-old",
            ComplianceDailyLimitReservationId = Guid.NewGuid(), AttemptedAt = DateTime.UtcNow.AddMinutes(-2) };
        var fresh = new PayoutAttempt { PayoutId = payout.Id, ProviderResponseId = "provider-new",
            ComplianceDailyLimitReservationId = Guid.NewGuid(), AttemptedAt = DateTime.UtcNow };
        payout.Attempts.Add(old); payout.Attempts.Add(fresh);
        return (payout, old, fresh);
    }
}
