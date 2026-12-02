using KorridorX.Models.Compliance;
using KorridorX.Services.Compliance;

namespace KorridorX.Tests;

public sealed class ComplianceDailyLimitLegacyCoexistenceTests
{
    private static ComplianceLimit Limit() => new()
    {
        CurrencyCode = "USD", PerTransferLimit = 500m, DailyLimit = 1000m, MonthlyLimit = 5000m
    };

    [Fact]
    public void FeatureOff_RetainsExistingDailyBoundary()
    {
        Assert.True(ComplianceLimitPolicy.Evaluate(100m, 900m, 900m, Limit()).IsAllowed);
        Assert.Equal("DAILY_LIMIT_EXCEEDED", ComplianceLimitPolicy.Evaluate(100m, 901m, 901m, Limit()).FailureCode);
    }

    [Fact]
    public void ReferenceDailyPolicy_ReplacesOnlyLegacyDailyCheck()
    {
        var decision = ComplianceLimitPolicy.Evaluate(100m, 2000m, 2000m, Limit(), enforceLegacyDaily: false);
        Assert.True(decision.IsAllowed);
        Assert.Equal(2000m, decision.DailyUsed);
    }

    [Fact]
    public void ReferenceDailyPolicy_RetainsPerTransferLimit()
    {
        var decision = ComplianceLimitPolicy.Evaluate(501m, 0m, 0m, Limit(), enforceLegacyDaily: false);
        Assert.Equal("PER_TRANSFER_LIMIT_EXCEEDED", decision.FailureCode);
    }

    [Fact]
    public void ReferenceDailyPolicy_RetainsMonthlyLimit()
    {
        var decision = ComplianceLimitPolicy.Evaluate(100m, 6000m, 4901m, Limit(), enforceLegacyDaily: false);
        Assert.Equal("MONTHLY_LIMIT_EXCEEDED", decision.FailureCode);
    }
}
