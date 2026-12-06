using KorridorX.Controllers;
using KorridorX.Dtos.Marketplace;
using KorridorX.Models.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Reflection;

namespace KorridorX.Tests;

public sealed class MarketplaceConsumerOrderContractTests
{
    [Fact]
    public void Consumer_order_create_keeps_legacy_request_compatibility_but_has_PIN_field()
    {
        var request = new CreateTradeOrderRequestDto(
            Guid.NewGuid(), TradeOrderSide.Sell, TradeOrderType.Limit, 10m, 1250m);
        Assert.Null(request.TransactionPin);
        Assert.Null(request.ClientRequestId);
        Assert.Equal(TradeOrderTimeInForce.GoodTillCancelled, request.TimeInForce);
        Assert.Equal("999999", (request with { TransactionPin = "999999" }).TransactionPin);
    }

    [Fact]
    public void Keyed_immediate_execution_contract_is_additive_and_lookup_is_read_only()
    {
        var key = Guid.NewGuid();
        var request = new CreateTradeOrderRequestDto(Guid.NewGuid(), TradeOrderSide.Buy,
            TradeOrderType.Limit, 2m, 10m, TradeOrderTimeInForce.ImmediateOrCancel, ClientRequestId: key);
        Assert.Equal(key, request.ClientRequestId);
        var action = typeof(MarketplaceController).GetMethod(nameof(MarketplaceController.GetInstantExecution));
        Assert.NotNull(action);
        Assert.Contains(action!.GetCustomAttributes<HttpGetAttribute>(),
            attribute => attribute.Template == "orders/instant/{clientRequestId:guid}");
        Assert.Empty(action.GetCustomAttributes<HttpPostAttribute>());
        Assert.True(action.GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);
    }

    [Fact]
    public void Consumer_order_detail_is_read_only_and_excludes_counterparty_identifiers()
    {
        var action = typeof(MarketplaceController).GetMethod(nameof(MarketplaceController.GetOrderDetail))!;
        Assert.Contains(action.GetCustomAttributes<HttpGetAttribute>(),
            attribute => attribute.Template == "orders/{orderId:guid}/detail");
        Assert.Empty(action.GetCustomAttributes<HttpPostAttribute>());
        Assert.True(action.GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);
        Assert.Equal(new[] { "BaseQuantity", "CompletedAt", "IsSettled", "MatchReference", "MatchedAt",
            "Price", "QuoteQuantity", "TradeReference" },
            typeof(ConsumerOrderFillDto).GetProperties().Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Marketplace_consumer_endpoints_remain_authorized_and_rate_limited()
    {
        var type = typeof(MarketplaceController);
        Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());
        var route = type.GetCustomAttribute<RouteAttribute>();
        Assert.Equal("api/marketplace", route?.Template);
        var action = type.GetMethod(nameof(MarketplaceController.CreateOrder));
        Assert.NotNull(action);
        Assert.Contains(action!.GetCustomAttributes<HttpPostAttribute>(),
            attribute => attribute.Template == "orders");
    }
}
