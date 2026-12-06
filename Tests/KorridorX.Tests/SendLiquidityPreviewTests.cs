using System.Reflection;
using Microsoft.Extensions.Configuration;
using KorridorX.Controllers;
using KorridorX.Services.Treasury;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KorridorX.Tests;

public sealed class SendLiquidityPreviewTests
{
    [Fact]
    public void Dispatch_pilot_requires_explicit_economics_environment_and_maintenance()
    {
        var transfer = new KorridorX.Models.Transfers.Transfer
        {
            TransferType = KorridorX.Models.Enums.TransferType.ConsumerToConsumer,
            CustomerProfileId = Guid.NewGuid(), ProviderCode = "Blaaiz", SourceCurrencyCode = "USD",
            DestinationCurrencyCode = "NGN", SourceAmount = 10m,
            Status = KorridorX.Models.Enums.TransferStatus.PaymentReceived,
            RiskDecision = KorridorX.Models.Enums.RiskDecision.Allow
        };
        var values = new Dictionary<string, string?>
        {
            ["HouseSendRouting:Environment"] = "Staging", ["HouseSendRouting:SourceCurrency"] = "USD",
            ["HouseSendRouting:DestinationCurrency"] = "NGN", ["HouseSendRouting:MaximumSourceAmount"] = "10",
            ["HouseSendRouting:EstimatedAdditionalCost"] = "50", ["HouseSendRouting:MinimumBenefit"] = "100",
            ["HouseSendRouting:PayoutFeeAllowance"] = "25"
        };
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Null(HouseSendDispatchPolicy.Read(config, transfer, "Production"));
        var disabled = Assert.IsType<HouseSendDispatchPolicy>(HouseSendDispatchPolicy.Read(config, transfer, "Staging"));
        Assert.False(disabled.CanStart(transfer, "System"));
        config["HouseSendRouting:Enabled"] = "true";
        Assert.False(HouseSendDispatchPolicy.Read(config, transfer, "Staging")!.CanStart(transfer, "System"));
        config["MarketplaceMaintenance:Enabled"] = "true";
        var enabled = Assert.IsType<HouseSendDispatchPolicy>(HouseSendDispatchPolicy.Read(config, transfer, "Staging"));
        Assert.True(enabled.CanStart(transfer, "System"));
        Assert.False(enabled.CanStart(transfer, "AdminRetry"));
        transfer.SourceAmount = 11m;
        Assert.False(enabled.CanStart(transfer, "System"));
        transfer.SourceAmount = 10m;
        transfer.IsOperationalHold = true;
        Assert.False(enabled.CanStart(transfer, "System"));
        transfer.IsOperationalHold = false;
        config["HouseSendRouting:PayoutFeeAllowance"] = "51";
        Assert.Null(HouseSendDispatchPolicy.Read(config, transfer, "Staging"));
        config["HouseSendRouting:PayoutFeeAllowance"] = null;
        Assert.Null(HouseSendDispatchPolicy.Read(config, transfer, "Staging"));
    }

    [Fact]
    public void Full_depth_estimates_proceeds_without_changing_customer_economics()
    {
        var result = SendLiquidityPreviewService.Evaluate(1000m, 1450000m, 1460m, 2000m, 1000m, 2,
            new SendLiquidityBid[] { new(400m, 1490m, true), new(600m, 1480m, true) });
        Assert.Equal("IndicativeCandidate", result.Outcome);
        Assert.Equal(1484000m, result.EstimatedGrossProceeds);
        Assert.Equal(1480000m, result.WorstPriceProceeds);
        Assert.Equal(1460000m, result.SnapshotProviderProceeds);
        Assert.Equal(22000m, result.EstimatedNetUplift);
        Assert.Equal(18000m, result.WorstCaseNetUplift);
        Assert.Equal(28000m, result.WorstCaseRecipientSurplus);
        Assert.Equal(1480m, result.IndicativeLimitPrice);
        Assert.False(result.ExecutionAllowed);
    }

    [Fact]
    public void Incomplete_depth_is_not_a_route_candidate()
    {
        var result = SendLiquidityPreviewService.Evaluate(10m, 100m, 10m, 0m, 1m, 2,
            new SendLiquidityBid[] { new(9m, 12m, true) });
        Assert.Equal("InsufficientDepth", result.Outcome);
        Assert.False(result.ExecutionAllowed);
    }

    [Fact]
    public void Costs_can_eliminate_indicative_advantage()
    {
        var result = SendLiquidityPreviewService.Evaluate(10m, 100m, 10m, 21m, 1m, 2,
            new SendLiquidityBid[] { new(10m, 12m, true) });
        Assert.Equal("InsufficientBenefit", result.Outcome);
    }

    [Fact]
    public void Worst_admitted_price_must_cover_the_minimum_benefit()
    {
        var result = SendLiquidityPreviewService.Evaluate(10m, 100m, 10m, 0m, 1m, 2,
            new SendLiquidityBid[] { new(9m, 20m, true), new(1m, 9m, true) });
        Assert.Equal("InsufficientBenefit", result.Outcome);
        Assert.True(result.EstimatedNetUplift > 0m);
    }

    [Fact]
    public void Higher_priority_unbacked_order_is_not_skipped()
    {
        var result = SendLiquidityPreviewService.Evaluate(10m, 100m, 10m, 0m, 1m, 2,
            new SendLiquidityBid[] { new(1m, 13m, false), new(10m, 12m, true) });
        Assert.Equal("InvalidRestingLiquidity", result.Outcome);
    }

    [Fact]
    public void Sub_minor_unit_fill_is_not_rounded_into_a_candidate()
    {
        var result = SendLiquidityPreviewService.Evaluate(1m, 1m, 1m, 0m, 0.01m, 2,
            new SendLiquidityBid[] { new(1m, 1.015m, true) });
        Assert.Equal("UnsupportedPrecision", result.Outcome);
    }

    [Fact]
    public void Zero_required_benefit_or_negative_cost_is_rejected()
    {
        Assert.Equal("InvalidEconomics", SendLiquidityPreviewService.Evaluate(1m, 1m, 1m, 0m, 0m, 2,
            Array.Empty<SendLiquidityBid>()).Outcome);
        Assert.Equal("InvalidEconomics", SendLiquidityPreviewService.Evaluate(1m, 1m, 1m, -1m, 1m, 2,
            Array.Empty<SendLiquidityBid>()).Outcome);
    }

    [Fact]
    public void Preview_only_route_is_admin_authorized_and_has_no_write_action()
    {
        var type = typeof(AdminSendLiquidityPreviewController);
        Assert.Equal("Admin,SuperAdmin,Operations", type.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
        Assert.Equal("api/admin/treasury/send-liquidity", type.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Equal("transfers/{transferId:guid}/preview", type.GetMethod(nameof(AdminSendLiquidityPreviewController.Preview))!
            .GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Empty(type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(x => x.GetCustomAttribute<HttpPostAttribute>() != null));
    }

    [Fact]
    public void Accounting_exposure_endpoint_is_read_only_and_not_profit_or_dispatch_authority()
    {
        var method = typeof(AdminSendLiquidityPreviewController).GetMethod(nameof(AdminSendLiquidityPreviewController.AccountingExposure));
        Assert.Equal("transfers/{transferId:guid}/accounting-exposure", method!.GetCustomAttribute<HttpGetAttribute>()!.Template);
        var report = new HouseSendAccountingExposure(Guid.NewGuid(), Guid.NewGuid(), "CAD", "NGN", 10m, 11m, 14500m,
            "Completed", "Successful", "FullySettled", 10m, 10m, 14800m, 0m, 11m, true, 300m, "TreasuryAccountingRequired");
        Assert.False(report.AccountingPosted); Assert.False(report.RealizedProfitVerified); Assert.False(report.PayoutAuthorized);
    }

    [Fact]
    public void Reconciliation_routes_are_read_only_and_links_require_the_deterministic_order_id()
    {
        var controller = typeof(AdminSendLiquidityPreviewController);
        Assert.Equal("transfers", controller.GetMethod(nameof(AdminSendLiquidityPreviewController.List))!
            .GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal("transfers/{transferId:guid}/reconciliation", controller.GetMethod(nameof(AdminSendLiquidityPreviewController.Reconciliation))!
            .GetCustomAttribute<HttpGetAttribute>()!.Template);
        var transfer = Guid.NewGuid();
        var order = HouseSendOrderStagingService.OrderIdForTransfer(transfer);
        var reference = $"KXSEND-{transfer:N}";
        Assert.Equal(transfer, HouseSendReconciliationReadService.ParseTransferLink(order, reference));
        Assert.Equal(transfer, HouseSendReconciliationReadService.ParseTransferLink(order, reference + "-0123456789ABCDEF"));
        Assert.Null(HouseSendReconciliationReadService.ParseTransferLink(Guid.NewGuid(), reference));
        Assert.Null(HouseSendReconciliationReadService.ParseTransferLink(order, reference + "-not-valid"));
    }

    private static SendLiquidityPreview Candidate() => new(Guid.NewGuid(), "USD", "NGN", 10m, 14500m,
        1460m, 1450m, 100m, DateTime.UtcNow,
        SendLiquidityPreviewService.Evaluate(10m, 14500m, 1460m, 50m, 100m, 2,
            new SendLiquidityBid[] { new(10m, 1480m, true) }));

    [Fact]
    public void Current_provider_rate_can_remove_the_saved_rate_advantage()
    {
        Assert.True(HouseSendExecutionAssessmentService.TryAssessBenefit(Candidate(), 1465m, 2, out var uplift));
        Assert.Equal(100m, uplift);
        Assert.False(HouseSendExecutionAssessmentService.TryAssessBenefit(Candidate(), 1470m, 2, out uplift));
        Assert.Equal(50m, uplift);
    }

    [Fact]
    public void Current_rate_benchmark_rounds_up_and_rejects_invalid_or_overflowing_economics()
    {
        Assert.False(HouseSendExecutionAssessmentService.TryAssessBenefit(Candidate(), 1465.0001m, 2, out var uplift));
        Assert.Equal(99.99m, uplift);
        Assert.False(HouseSendExecutionAssessmentService.TryAssessBenefit(Candidate(), 0m, 2, out _));
        Assert.False(HouseSendExecutionAssessmentService.TryAssessBenefit(Candidate(), decimal.MaxValue, 2, out _));
    }

    private static KorridorX.Providers.Fx.FxProviderRate Rate(DateTime now) => new("USD", "NGN", 1460m,
        "rate", now.AddSeconds(-2), now.AddSeconds(-2), now.AddSeconds(-1), "connection", Guid.NewGuid(), true, false);

    [Fact]
    public void Current_rate_must_match_direction_connection_configured_id_and_send_capability()
    {
        var now = DateTime.UtcNow;
        var rate = Rate(now);
        bool Valid(KorridorX.Providers.Fx.FxProviderRate r) => HouseSendExecutionAssessmentService.IsCurrentRate(
            r, "USD", "NGN", "connection", "rate", now.AddSeconds(-3), now);
        Assert.True(Valid(rate));
        Assert.False(Valid(rate with { DestinationCurrencyCode = "GBP" }));
        Assert.False(Valid(rate with { ConnectionKey = "different" }));
        Assert.False(Valid(rate with { ProviderRateId = "different" }));
        Assert.False(Valid(rate with { SendEnabled = false }));
        Assert.False(Valid(rate with { RequestLogId = Guid.Empty }));
    }

    [Fact]
    public void Cached_future_stale_or_overlong_rate_checks_are_rejected()
    {
        var now = DateTime.UtcNow;
        var rate = Rate(now);
        bool Valid(KorridorX.Providers.Fx.FxProviderRate r, DateTime start) => HouseSendExecutionAssessmentService.IsCurrentRate(
            r, "USD", "NGN", "connection", "rate", start, now);
        Assert.False(Valid(rate with { RequestedAtUtc = now.AddMinutes(-1) }, now.AddSeconds(-3)));
        Assert.False(Valid(rate with { ReceivedAtUtc = now.AddSeconds(1) }, now.AddSeconds(-3)));
        Assert.False(Valid(rate with { ProviderTimestampUtc = now.AddMinutes(-2) }, now.AddSeconds(-3)));
        Assert.False(Valid(rate, now.AddSeconds(-31)));
        Assert.True(Valid(rate with { ProviderTimestampUtc = null }, now.AddSeconds(-3)));
    }

    [Fact]
    public void Even_current_checks_are_not_execution_authority()
    {
        var result = new HouseSendExecutionAssessment("CurrentChecksPassed", 1460m, 150m, DateTime.UtcNow, true);
        Assert.False(result.ExecutionAllowed);
    }
}
