using KorridorX.Data;
using KorridorX.Dtos.Auth;
using KorridorX.Dtos.Marketplace;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Marketplace;
using KorridorX.Services.FinancialCore;
using KorridorX.Services.Marketplace;
using KorridorX.Services.Treasury;
using KorridorX.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace KorridorX.Tests;

// Canonical marketplace pairs and treasury wallets are shared within a fixture.
// Keep these scenarios isolated from the routed Send end-to-end fixture, which
// independently provisions CAD/NGN and the same canonical house accounts.
// Both collections are non-parallel; the existing fixture resets only the
// configured disposable database's public schema at collection initialization.
[CollectionDefinition("MarketplaceTradingWorkflowDatabase", DisableParallelization = true)]
public sealed class MarketplaceTradingWorkflowDatabaseCollection : ICollectionFixture<ReleaseCandidateDatabaseFixture>
{
    public const string Name = "MarketplaceTradingWorkflowDatabase";
}

[Collection(MarketplaceTradingWorkflowDatabaseCollection.Name)]
public sealed class MarketplaceTradingWorkflowTests
{
    private readonly ReleaseCandidateDatabaseFixture _fixture;

    public MarketplaceTradingWorkflowTests(ReleaseCandidateDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [DatabaseIntegrationFact]
    public async Task Partial_fill_settles_first_match_and_keeps_remaining_buy_reservation_active()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "USDT",
            "CAD");

        var seller = await CreateApprovedTraderAsync(
            db,
            "partial-seller",
            baseAssetCode: "USDT",
            quoteAssetCode: "CAD",
            baseBalance: 10m,
            quoteBalance: 0m);

        var buyer = await CreateApprovedTraderAsync(
            db,
            "partial-buyer",
            baseAssetCode: "USDT",
            quoteAssetCode: "CAD",
            baseBalance: 0m,
            quoteBalance: 200m);

        var sell = await orders.CreateOrderAsync(
            seller.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Sell, 4m, 10m));

        var buy = await orders.CreateOrderAsync(
            buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 10m, 12m));

        var refreshedSell = await orders.GetOrderAsync(seller.UserId, sell.Id);

        Assert.Equal(TradeOrderStatus.Filled, refreshedSell.Status);
        Assert.Equal(TradeOrderStatus.PartiallyFilled, buy.Status);
        Assert.Equal(4m, buy.FilledQuantity);
        Assert.Equal(6m, buy.RemainingQuantity);
        Assert.Equal(10m, buy.AverageFillPrice);

        db.ChangeTracker.Clear();

        var buyerReservationId = await db.TradeOrders
            .Where(x => x.Id == buy.Id)
            .Select(x => x.ReservationId!.Value)
            .SingleAsync();

        var buyerReservation = await db.FinancialReservations
            .SingleAsync(x => x.Id == buyerReservationId);

        Assert.Equal(FinancialReservationStatus.Active, buyerReservation.Status);
        Assert.Equal(120m, buyerReservation.Amount);
        Assert.Equal(40m, buyerReservation.CapturedAmount);
        Assert.Equal(0m, buyerReservation.ReleasedAmount);
        Assert.Equal(80m, buyerReservation.RemainingAmount);

        var buyerQuote = await db.FinancialAccounts.SingleAsync(x => x.Id == buyer.QuoteAccountId);
        var buyerBase = await db.FinancialAccounts.SingleAsync(x => x.Id == buyer.BaseAccountId);

        Assert.Equal(80m, buyerQuote.HeldBalance);
        Assert.Equal(80m, buyerQuote.AvailableBalance);
        Assert.Equal(160m, buyerQuote.SettledBalance);
        Assert.Equal(4m, buyerBase.AvailableBalance);
        Assert.Equal(4m, buyerBase.SettledBalance);

        Assert.Equal(1, await db.TradeMatches.CountAsync(x => x.MarketplacePairId == pair.Id));
        Assert.Equal(1, await db.Trades.CountAsync(x => x.MarketplacePairId == pair.Id));
        var settledTrade = await db.Trades.AsNoTracking().SingleAsync(x => x.MarketplacePairId == pair.Id);
        var notices = await db.NotificationMessages.AsNoTracking()
            .Where(x => x.RelatedEntityType == "MarketplaceTrade" && x.RelatedEntityId == settledTrade.Id.ToString() && x.Channel == "Email")
            .ToListAsync();
        Assert.Equal(2, notices.Count);
        var buyNotice = Assert.Single(notices, x => x.UserId == buyer.UserId);
        var sellNotice = Assert.Single(notices, x => x.UserId == seller.UserId);
        Assert.Equal("Your KorridorX trade has settled", buyNotice.Subject);
        Assert.Equal("Pending", buyNotice.Status);
        Assert.Contains("Received: USDT 4.00", buyNotice.Body);
        Assert.Contains("Sold: CAD 40.00", buyNotice.Body);
        Assert.Contains("Unmatched order quantity at settlement: USDT 6.00", buyNotice.Body);
        Assert.Contains("Received: CAD 40.00", sellNotice.Body);
        Assert.Contains("Sold: USDT 4.00", sellNotice.Body);
        Assert.Contains(settledTrade.Reference, buyNotice.Body);
        Assert.DoesNotContain(sellNotice.Recipient, buyNotice.Body);
        Assert.DoesNotContain(buyNotice.Recipient, sellNotice.Body);

        var detail = await orders.GetConsumerOrderDetailAsync(buyer.UserId, buy.Id, 1, 1);
        Assert.NotNull(detail);
        Assert.Equal(TradeOrderStatus.PartiallyFilled, detail!.Order.Status);
        Assert.Equal("USDT", detail.BaseAssetCode);
        Assert.Equal("CAD", detail.QuoteAssetCode);
        Assert.Equal(4m, detail.SettledBaseQuantity);
        Assert.Equal(40m, detail.SettledQuoteQuantity);
        Assert.Equal(0m, detail.UnsettledBaseQuantity);
        Assert.Equal(1, detail.TotalFills);
        var fill = Assert.Single(detail.Fills);
        Assert.True(fill.IsSettled);
        Assert.NotNull(fill.CompletedAt);
        Assert.NotNull(fill.TradeReference);
        Assert.Equal(10m, fill.Price);
        Assert.Null(await orders.GetConsumerOrderDetailAsync(seller.UserId, buy.Id));
        Assert.Null(await orders.GetConsumerOrderDetailAsync(buyer.UserId, Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            orders.GetConsumerOrderDetailAsync(buyer.UserId, buy.Id, 0));
        // A second page beyond the available fills does not change the aggregates.
        var next = await orders.GetConsumerOrderDetailAsync(buyer.UserId, buy.Id, 2, 1);
        Assert.Empty(next!.Fills);
        Assert.Equal(detail.SettledBaseQuantity, next.SettledBaseQuantity);
    }

    [DatabaseIntegrationFact]
    public async Task Fully_filled_buy_order_releases_price_improvement_residual()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "USDC",
            "CAD");

        var seller = await CreateApprovedTraderAsync(
            db,
            "improvement-seller",
            "USDC",
            "CAD",
            10m,
            0m);

        var buyer = await CreateApprovedTraderAsync(
            db,
            "improvement-buyer",
            "USDC",
            "CAD",
            0m,
            200m);

        await orders.CreateOrderAsync(
            seller.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Sell, 10m, 10m));

        var buy = await orders.CreateOrderAsync(
            buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 10m, 12m));

        Assert.Equal(TradeOrderStatus.Filled, buy.Status);
        Assert.Equal(10m, buy.AverageFillPrice);

        db.ChangeTracker.Clear();

        var reservationId = await db.TradeOrders
            .Where(x => x.Id == buy.Id)
            .Select(x => x.ReservationId!.Value)
            .SingleAsync();

        var reservation = await db.FinancialReservations.SingleAsync(x => x.Id == reservationId);

        Assert.Equal(120m, reservation.Amount);
        Assert.Equal(100m, reservation.CapturedAmount);
        Assert.Equal(20m, reservation.ReleasedAmount);
        Assert.Equal(0m, reservation.RemainingAmount);
        Assert.Equal(FinancialReservationStatus.Captured, reservation.Status);

        var quote = await db.FinancialAccounts.SingleAsync(x => x.Id == buyer.QuoteAccountId);
        Assert.Equal(0m, quote.HeldBalance);
        Assert.Equal(100m, quote.AvailableBalance);
        Assert.Equal(100m, quote.SettledBalance);
    }

    [DatabaseIntegrationFact]
    public async Task Immediate_or_cancel_order_releases_full_hold_when_no_match_exists()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "EUR",
            "USD");

        var buyer = await CreateApprovedTraderAsync(
            db,
            "ioc-buyer",
            "EUR",
            "USD",
            0m,
            50m);

        var order = await orders.CreateOrderAsync(
            buyer.UserId,
            new CreateTradeOrderRequestDto(
                pair.Id,
                TradeOrderSide.Buy,
                TradeOrderType.Limit,
                5m,
                5m,
                TradeOrderTimeInForce.ImmediateOrCancel));

        Assert.Equal(TradeOrderStatus.Cancelled, order.Status);
        Assert.NotNull(order.ExpiresAt);
        Assert.Equal(order.OpenedAt!.Value.AddMinutes(1), order.ExpiresAt!.Value);

        db.ChangeTracker.Clear();

        var storedOrder = await db.TradeOrders.SingleAsync(x => x.Id == order.Id);
        var reservation = await db.FinancialReservations.SingleAsync(
            x => x.Id == storedOrder.ReservationId!.Value);
        var quote = await db.FinancialAccounts.SingleAsync(x => x.Id == buyer.QuoteAccountId);

        Assert.Equal(FinancialReservationStatus.Released, reservation.Status);
        Assert.Equal(25m, reservation.Amount);
        Assert.Equal(0m, reservation.CapturedAmount);
        Assert.Equal(25m, reservation.ReleasedAmount);
        Assert.Equal(0m, quote.HeldBalance);
        Assert.Equal(50m, quote.AvailableBalance);
        Assert.Equal(50m, quote.SettledBalance);
    }

    [DatabaseIntegrationFact]
    public async Task Matching_engine_prevents_self_matching()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "GBP",
            "USD");

        // Regression: the same PostgreSQL query must work for an empty book.
        var emptyBook = await orders.GetOrderBookAsync(pair.Id);
        Assert.Equal(pair.Id, emptyBook.MarketplacePairId);
        Assert.Equal(pair.Code, emptyBook.PairCode);
        Assert.Empty(emptyBook.Bids);
        Assert.Empty(emptyBook.Asks);

        var trader = await CreateApprovedTraderAsync(
            db,
            "self-match",
            "GBP",
            "USD",
            10m,
            100m);

        var sell = await orders.CreateOrderAsync(
            trader.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));

        var buy = await orders.CreateOrderAsync(
            trader.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 10m));

        Assert.Equal(TradeOrderStatus.Open, sell.Status);
        Assert.Equal(TradeOrderStatus.Open, buy.Status);

        // Regression: both grouped sides must be translated and materialized.
        var book = await orders.GetOrderBookAsync(pair.Id);
        var bid = Assert.Single(book.Bids);
        var ask = Assert.Single(book.Asks);
        Assert.Equal(10m, bid.Price);
        Assert.Equal(2m, bid.Quantity);
        Assert.Equal(1, bid.OrderCount);
        Assert.Equal(10m, ask.Price);
        Assert.Equal(2m, ask.Quantity);
        Assert.Equal(1, ask.OrderCount);

        Assert.Equal(
            0,
            await db.TradeMatches.CountAsync(x => x.MarketplacePairId == pair.Id));
    }

    [DatabaseIntegrationFact]
    public async Task Paused_pair_blocks_matching_without_releasing_existing_orders()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var matching = scope.ServiceProvider.GetRequiredService<IMarketplaceMatchingEngine>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "NGN",
            "USD");

        var seller = await CreateApprovedTraderAsync(
            db,
            "pause-seller",
            "NGN",
            "USD",
            10m,
            0m);

        var buyer = await CreateApprovedTraderAsync(
            db,
            "pause-buyer",
            "NGN",
            "USD",
            0m,
            100m);

        var sell = await orders.CreateOrderAsync(
            seller.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));

        var buy = await orders.CreateOrderAsync(
            buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 9m));

        await operations.SetPairStatusAsync(pair.Id, MarketplacePairStatus.Paused, null);

        db.ChangeTracker.Clear();
        var storedBuy = await db.TradeOrders.SingleAsync(x => x.Id == buy.Id);
        storedBuy.LimitPrice = 11m;
        storedBuy.LastUpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        var matched = await matching.MatchOrderAsync(buy.Id);

        Assert.Equal(0, matched);
        Assert.Equal(
            0,
            await db.TradeMatches.CountAsync(x => x.MarketplacePairId == pair.Id));

        var storedSell = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == sell.Id);
        var refreshedBuy = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == buy.Id);

        Assert.Equal(TradeOrderStatus.Open, storedSell.Status);
        Assert.Equal(TradeOrderStatus.Open, refreshedBuy.Status);

        var sellerReservation = await db.FinancialReservations
            .AsNoTracking()
            .SingleAsync(x => x.Id == storedSell.ReservationId!.Value);
        var buyerReservation = await db.FinancialReservations
            .AsNoTracking()
            .SingleAsync(x => x.Id == refreshedBuy.ReservationId!.Value);

        Assert.Equal(FinancialReservationStatus.Active, sellerReservation.Status);
        Assert.Equal(FinancialReservationStatus.Active, buyerReservation.Status);
    }

    [DatabaseIntegrationFact]
    public async Task Repeated_settlement_of_completed_match_is_idempotent()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var settlement = scope.ServiceProvider.GetRequiredService<IMarketplaceSettlementService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "USDT",
            "USDC");

        var seller = await CreateApprovedTraderAsync(
            db,
            "idempotent-seller",
            "USDT",
            "USDC",
            5m,
            0m);

        var buyer = await CreateApprovedTraderAsync(
            db,
            "idempotent-buyer",
            "USDT",
            "USDC",
            0m,
            50m);

        await orders.CreateOrderAsync(
            seller.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));

        await orders.CreateOrderAsync(
            buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 10m));

        db.ChangeTracker.Clear();

        var matchId = await db.TradeMatches
            .Where(x => x.MarketplacePairId == pair.Id)
            .Select(x => x.Id)
            .SingleAsync();

        var tradeId = await db.Trades.Where(x => x.TradeMatchId == matchId).Select(x => x.Id).SingleAsync();
        var noticeIdsBefore = await db.NotificationMessages.AsNoTracking()
            .Where(x => x.RelatedEntityType == "MarketplaceTrade" && x.RelatedEntityId == tradeId.ToString() && x.Channel == "Email")
            .OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
        Assert.Equal(2, noticeIdsBefore.Count);
        var tradesBefore = await db.Trades.CountAsync(x => x.TradeMatchId == matchId);
        var settlementLedgerBefore = await db.LedgerTransactions.CountAsync(
            x => x.IdempotencyScope == "MarketplaceSettlement" &&
                 x.ContextEntityType == nameof(TradeMatch) &&
                 x.ContextEntityId == matchId);

        await settlement.SettleMatchAsync(matchId);

        db.ChangeTracker.Clear();

        var tradesAfter = await db.Trades.CountAsync(x => x.TradeMatchId == matchId);
        var settlementLedgerAfter = await db.LedgerTransactions.CountAsync(
            x => x.IdempotencyScope == "MarketplaceSettlement" &&
                 x.ContextEntityType == nameof(TradeMatch) &&
                 x.ContextEntityId == matchId);

        Assert.Equal(1, tradesBefore);
        Assert.Equal(tradesBefore, tradesAfter);
        Assert.Equal(2, settlementLedgerBefore);
        Assert.Equal(settlementLedgerBefore, settlementLedgerAfter);
        var noticeIdsAfter = await db.NotificationMessages.AsNoTracking()
            .Where(x => x.RelatedEntityType == "MarketplaceTrade" && x.RelatedEntityId == tradeId.ToString() && x.Channel == "Email")
            .OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
        Assert.Equal(noticeIdsBefore.ToArray(), noticeIdsAfter.ToArray());
    }

    [DatabaseIntegrationFact]
    public async Task Expiry_maintenance_releases_uncommitted_hold_and_marks_order_expired()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "CAD",
            "USD");

        var buyer = await CreateApprovedTraderAsync(
            db,
            "expiry-buyer",
            "CAD",
            "USD",
            0m,
            50m);

        var order = await orders.CreateOrderAsync(
            buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 5m));

        db.ChangeTracker.Clear();

        var storedOrder = await db.TradeOrders.SingleAsync(x => x.Id == order.Id);
        storedOrder.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();

        var result = await operations.ExpireOrdersAsync();

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.ExpiredOrders);
        Assert.Equal(10m, result.ReleasedAmount);
        Assert.Empty(result.Failures);

        db.ChangeTracker.Clear();

        storedOrder = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == order.Id);
        var reservation = await db.FinancialReservations
            .AsNoTracking()
            .SingleAsync(x => x.Id == storedOrder.ReservationId!.Value);
        var quote = await db.FinancialAccounts
            .AsNoTracking()
            .SingleAsync(x => x.Id == buyer.QuoteAccountId);

        Assert.Equal(TradeOrderStatus.Expired, storedOrder.Status);
        Assert.Equal(FinancialReservationStatus.Released, reservation.Status);
        Assert.Equal(10m, reservation.ReleasedAmount);
        Assert.Equal(0m, quote.HeldBalance);
        Assert.Equal(50m, quote.AvailableBalance);
    }

    [DatabaseIntegrationFact]
    public async Task Settlement_recovery_processes_existing_matched_trade()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "EUR",
            "CAD");

        var seller = await CreateApprovedTraderAsync(
            db,
            "recovery-seller",
            "EUR",
            "CAD",
            5m,
            0m);

        var buyer = await CreateApprovedTraderAsync(
            db,
            "recovery-buyer",
            "EUR",
            "CAD",
            0m,
            50m);

        var sellerOrder = NewStoredOrder(
            pair,
            seller,
            TradeOrderSide.Sell,
            2m,
            10m);

        var buyerOrder = NewStoredOrder(
            pair,
            buyer,
            TradeOrderSide.Buy,
            2m,
            10m);

        db.TradeOrders.AddRange(sellerOrder, buyerOrder);
        await db.SaveChangesAsync();

        var sellerReservation = await reservations.ReserveAsync(
            seller.BaseAccountId,
            FinancialReservationType.MarketplaceTrade,
            nameof(TradeOrder),
            sellerOrder.Id,
            2m,
            seller.UserId,
            nameof(MarketplacePair),
            pair.Id);

        var buyerReservation = await reservations.ReserveAsync(
            buyer.QuoteAccountId,
            FinancialReservationType.MarketplaceTrade,
            nameof(TradeOrder),
            buyerOrder.Id,
            20m,
            buyer.UserId,
            nameof(MarketplacePair),
            pair.Id);

        sellerOrder.ReservationId = sellerReservation.Id;
        buyerOrder.ReservationId = buyerReservation.Id;

        var match = new TradeMatch
        {
            Reference = TestReference("MAT"),
            MarketplacePairId = pair.Id,
            BuyOrderId = buyerOrder.Id,
            SellOrderId = sellerOrder.Id,
            MakerOrderId = sellerOrder.Id,
            TakerOrderId = buyerOrder.Id,
            Price = 10m,
            BaseQuantity = 2m,
            QuoteQuantity = 20m,
            Status = TradeMatchStatus.Matched,
            MatchedAt = DateTime.UtcNow
        };

        db.TradeMatches.Add(match);
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();

        var result = await operations.RecoverSettlementsAsync();

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.RecoveredMatches);
        Assert.Empty(result.Failures);

        db.ChangeTracker.Clear();

        var storedMatch = await db.TradeMatches.AsNoTracking().SingleAsync(x => x.Id == match.Id);
        var trade = await db.Trades.AsNoTracking().SingleAsync(x => x.TradeMatchId == match.Id);
        var buyerBase = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.BaseAccountId);
        var sellerQuote = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == seller.QuoteAccountId);

        Assert.Equal(TradeMatchStatus.Settled, storedMatch.Status);
        Assert.Equal(TradeStatus.Completed, trade.Status);
        Assert.Equal(2m, buyerBase.AvailableBalance);
        Assert.Equal(2m, buyerBase.SettledBalance);
        Assert.Equal(20m, sellerQuote.AvailableBalance);
        Assert.Equal(20m, sellerQuote.SettledBalance);
    }

    [DatabaseIntegrationFact]
    public async Task Matching_uses_price_then_time_priority()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();

        var pair = await CreatePairAsync(
            operations,
            "GBP",
            "CAD");

        var sellerOne = await CreateApprovedTraderAsync(
            db,
            "priority-seller-one",
            "GBP",
            "CAD",
            2m,
            0m);

        var sellerTwo = await CreateApprovedTraderAsync(
            db,
            "priority-seller-two",
            "GBP",
            "CAD",
            2m,
            0m);

        var buyer = await CreateApprovedTraderAsync(
            db,
            "priority-buyer",
            "GBP",
            "CAD",
            0m,
            100m);

        var worsePrice = await orders.CreateOrderAsync(
            sellerOne.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Sell, 1m, 11m));

        var bestPrice = await orders.CreateOrderAsync(
            sellerTwo.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Sell, 1m, 10m));

        await orders.CreateOrderAsync(
            buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 1m, 12m));

        db.ChangeTracker.Clear();

        var firstMatch = await db.TradeMatches
            .AsNoTracking()
            .Where(x => x.MarketplacePairId == pair.Id)
            .OrderBy(x => x.MatchedAt)
            .ThenBy(x => x.Id)
            .FirstAsync();

        Assert.Equal(bestPrice.Id, firstMatch.SellOrderId);
        Assert.Equal(10m, firstMatch.Price);

        var worseStored = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == worsePrice.Id);
        Assert.Equal(TradeOrderStatus.Open, worseStored.Status);
    }

    [DatabaseIntegrationFact]
    public async Task Immediate_order_with_failed_settlement_releases_only_unmatched_hold()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var settlement = scope.ServiceProvider.GetRequiredService<IMarketplaceSettlementService>();
        var pair = await CreatePairAsync(operations, "NGN", "EUR");
        var seller = await CreateApprovedTraderAsync(db, "ioc-failed-seller", "NGN", "EUR", 2m, 0m);
        var buyer = await CreateApprovedTraderAsync(db, "ioc-failed-buyer", "NGN", "EUR", 0m, 100m);
        await orders.CreateOrderAsync(seller.UserId, LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));

        var failing = new MarketplaceOrderService(db, reservations,
            new MarketplaceMatchingEngine(db, new FailingSettlement()),
            NullLogger<MarketplaceOrderService>.Instance);
        var key = Guid.NewGuid();
        var intent = LimitOrder(pair.Id, TradeOrderSide.Buy, 5m, 12m) with
            { TimeInForce = TradeOrderTimeInForce.ImmediateOrCancel, ClientRequestId = key };
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.CreateOrderAsync(buyer.UserId, intent));

        db.ChangeTracker.Clear();
        var order = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.OwnerId == buyer.UserId && x.MarketplacePairId == pair.Id);
        var reservation = await db.FinancialReservations.AsNoTracking().SingleAsync(x => x.Id == order.ReservationId);
        var match = await db.TradeMatches.AsNoTracking().SingleAsync(x => x.BuyOrderId == order.Id);
        Assert.Equal(TradeOrderStatus.Cancelled, order.Status);
        Assert.Equal(2m, order.FilledQuantity);
        Assert.Equal(TradeMatchStatus.Matched, match.Status);
        Assert.Equal(40m, reservation.ReleasedAmount);
        Assert.Equal(20m, reservation.RemainingAmount);
        var pending = await orders.GetInstantExecutionAsync(buyer.UserId, key);
        Assert.NotNull(pending);
        Assert.Equal(0m, pending!.SettledBaseQuantity);
        Assert.Equal(2m, pending.UnsettledBaseQuantity);
        var pendingDetail = await orders.GetConsumerOrderDetailAsync(buyer.UserId, order.Id);
        Assert.NotNull(pendingDetail);
        Assert.Equal(TradeOrderStatus.Cancelled, pendingDetail!.Order.Status);
        Assert.NotNull(pendingDetail.CancelledAt);
        Assert.Equal(0m, pendingDetail.SettledBaseQuantity);
        Assert.Equal(2m, pendingDetail.UnsettledBaseQuantity);
        var pendingFill = Assert.Single(pendingDetail.Fills);
        Assert.False(pendingFill.IsSettled);
        Assert.Null(pendingFill.CompletedAt);
        Assert.Null(pendingFill.TradeReference);
        Assert.False(await db.NotificationMessages.AnyAsync(x => x.RelatedEntityType == "MarketplaceTrade" &&
            (x.UserId == buyer.UserId || x.UserId == seller.UserId)));
        // Replay must not restart matching, even when the initial POST failed.
        Assert.Equal(order.Id, (await failing.CreateOrderAsync(buyer.UserId, intent)).Id);
        Assert.Equal(1, await db.TradeOrders.CountAsync(x => x.OwnerId == buyer.UserId && x.MarketplacePairId == pair.Id));
        await settlement.SettleMatchAsync(match.Id);
        db.ChangeTracker.Clear();
        var wallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.QuoteAccountId);
        Assert.Equal(0m, wallet.HeldBalance);
        Assert.Equal(80m, wallet.AvailableBalance);
        Assert.Equal(TradeMatchStatus.Settled, (await db.TradeMatches.AsNoTracking().SingleAsync(x => x.Id == match.Id)).Status);
        var complete = await orders.GetInstantExecutionAsync(buyer.UserId, key);
        Assert.NotNull(complete);
        Assert.Equal(2m, complete!.SettledBaseQuantity);
        Assert.Equal(20m, complete.SettledQuoteQuantity);
        Assert.Equal(0m, complete.UnsettledBaseQuantity);
        var settledDetail = await orders.GetConsumerOrderDetailAsync(buyer.UserId, order.Id);
        Assert.Equal(2m, settledDetail!.SettledBaseQuantity);
        Assert.Equal(20m, settledDetail.SettledQuoteQuantity);
        Assert.Equal(0m, settledDetail.UnsettledBaseQuantity);
        Assert.True(Assert.Single(settledDetail.Fills).IsSettled);
        Assert.Equal(2, await db.NotificationMessages.CountAsync(x => x.RelatedEntityType == "MarketplaceTrade" &&
            x.Channel == "Email" && (x.UserId == buyer.UserId || x.UserId == seller.UserId)));
    }

    [DatabaseIntegrationFact]
    public async Task Closed_buy_order_keeps_other_unsettled_match_obligations()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var settlement = scope.ServiceProvider.GetRequiredService<IMarketplaceSettlementService>();
        var pair = await CreatePairAsync(operations, "NGN", "GBP");
        var sellerA = await CreateApprovedTraderAsync(db, "pending-a", "NGN", "GBP", 2m, 0m);
        var sellerB = await CreateApprovedTraderAsync(db, "pending-b", "NGN", "GBP", 3m, 0m);
        var buyer = await CreateApprovedTraderAsync(db, "pending-buyer", "NGN", "GBP", 0m, 100m);
        await orders.CreateOrderAsync(sellerA.UserId, LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));
        var failing = new MarketplaceOrderService(db, reservations,
            new MarketplaceMatchingEngine(db, new FailingSettlement()),
            NullLogger<MarketplaceOrderService>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.CreateOrderAsync(buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 5m, 12m)));
        db.ChangeTracker.Clear();
        var buy = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.OwnerId == buyer.UserId && x.MarketplacePairId == pair.Id);
        var first = await db.TradeMatches.AsNoTracking().SingleAsync(x => x.BuyOrderId == buy.Id);
        Assert.Equal(TradeMatchStatus.Matched, first.Status);
        await orders.CreateOrderAsync(sellerB.UserId, LimitOrder(pair.Id, TradeOrderSide.Sell, 3m, 11m));
        db.ChangeTracker.Clear();
        var held = await db.FinancialReservations.AsNoTracking().SingleAsync(x => x.Id == buy.ReservationId);
        Assert.Equal(36m, held.CapturedAmount); // maker is the resting buy at 12
        Assert.Equal(4m, held.ReleasedAmount);
        Assert.Equal(20m, held.RemainingAmount);
        await settlement.SettleMatchAsync(first.Id);
        db.ChangeTracker.Clear();
        var wallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.QuoteAccountId);
        Assert.Equal(0m, wallet.HeldBalance);
        Assert.Equal(44m, wallet.AvailableBalance);
        Assert.Equal(2, await db.Trades.CountAsync(x => x.MarketplacePairId == pair.Id && x.Status == TradeStatus.Completed));
    }

    [DatabaseIntegrationFact]
    public async Task Immediate_orders_are_not_resting_liquidity_and_expired_incoming_orders_do_not_match()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var matching = scope.ServiceProvider.GetRequiredService<IMarketplaceMatchingEngine>();
        var pair = await CreatePairAsync(operations, "CAD", "EUR");
        var seller = await CreateApprovedTraderAsync(db, "stale-ioc-seller", "CAD", "EUR", 2m, 0m);
        var buyer = await CreateApprovedTraderAsync(db, "stale-ioc-buyer", "CAD", "EUR", 0m, 50m);
        var sell = await orders.CreateOrderAsync(seller.UserId, LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));
        db.ChangeTracker.Clear();
        var stored = await db.TradeOrders.SingleAsync(x => x.Id == sell.Id);
        stored.TimeInForce = TradeOrderTimeInForce.ImmediateOrCancel;
        stored.ExpiresAt = DateTime.UtcNow.AddMinutes(5);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Empty((await orders.GetOrderBookAsync(pair.Id)).Asks);
        var buy = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 10m));
        Assert.Equal(TradeOrderStatus.Open, buy.Status);
        db.ChangeTracker.Clear();
        stored = await db.TradeOrders.SingleAsync(x => x.Id == sell.Id);
        stored.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(0, await matching.MatchOrderAsync(sell.Id));
        Assert.Equal(0, await db.TradeMatches.CountAsync(x => x.MarketplacePairId == pair.Id));
        // Exercise existing expiry maintenance as the durable fallback.
        var expired = await operations.ExpireOrdersAsync();
        Assert.DoesNotContain(expired.Failures, x => x.EntityId == sell.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(TradeOrderStatus.Expired, (await orders.GetOrderAsync(seller.UserId, sell.Id)).Status);
        var wallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == seller.BaseAccountId);
        Assert.Equal(0m, wallet.HeldBalance);
        Assert.Equal(2m, wallet.AvailableBalance);
        await orders.CancelOrderAsync(buyer.UserId, buy.Id);
    }

    [DatabaseIntegrationFact]
    public async Task Keyed_immediate_execution_replays_without_another_reservation_and_is_owner_scoped()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var pair = await CreatePairAsync(operations, "GBP", "EUR");
        var seller = await CreateApprovedTraderAsync(db, "keyed-seller", "GBP", "EUR", 2m, 0m);
        var buyer = await CreateApprovedTraderAsync(db, "keyed-buyer", "GBP", "EUR", 0m, 100m);
        var key = Guid.NewGuid();
        var request = LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 12m) with
            { TimeInForce = TradeOrderTimeInForce.ImmediateOrCancel, ClientRequestId = key };
        Assert.Null(await orders.GetInstantExecutionAsync(buyer.UserId, key));
        await Assert.ThrowsAsync<InvalidOperationException>(() => orders.CreateOrderAsync(buyer.UserId,
            request with { ClientRequestId = Guid.Empty }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => orders.CreateOrderAsync(buyer.UserId,
            request with { TimeInForce = TradeOrderTimeInForce.GoodTillCancelled }));
        await orders.CreateOrderAsync(seller.UserId, LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));
        var first = await orders.CreateOrderAsync(buyer.UserId, request);
        Assert.Equal(TradeOrderStatus.Filled, first.Status);
        var replay = await orders.CreateOrderAsync(buyer.UserId, request);
        Assert.Equal(first.Id, replay.Id);
        Assert.Null(await orders.GetInstantExecutionAsync(seller.UserId, key));
        await Assert.ThrowsAsync<InvalidOperationException>(() => orders.CreateOrderAsync(buyer.UserId, request with { Quantity = 3m }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => orders.CreateOrderAsync(buyer.UserId, request with { LimitPrice = 13m }));
        var result = await orders.GetInstantExecutionAsync(buyer.UserId, key);
        Assert.NotNull(result);
        Assert.Equal(first.Id, result!.Order.Id);
        Assert.Equal(2m, result.SettledBaseQuantity);
        Assert.Equal(20m, result.SettledQuoteQuantity);
        Assert.Equal(0m, result.UnsettledBaseQuantity);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.TradeOrders.CountAsync(x => x.OwnerId == buyer.UserId && x.MarketplacePairId == pair.Id));
        Assert.Equal(1, await db.Trades.CountAsync(x => x.MarketplacePairId == pair.Id));
        var wallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.QuoteAccountId);
        Assert.Equal(80m, wallet.AvailableBalance);
        Assert.Equal(0m, wallet.HeldBalance);
    }

    [DatabaseIntegrationFact]
    public async Task Concurrent_keyed_immediate_orders_create_only_one_order_and_release_unfilled_hold()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var pair = await CreatePairAsync(operations, "USDT", "EUR");
        var buyer = await CreateApprovedTraderAsync(db, "keyed-race", "USDT", "EUR", 0m, 100m);
        var key = Guid.NewGuid();
        var request = LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 10m) with
            { TimeInForce = TradeOrderTimeInForce.ImmediateOrCancel, ClientRequestId = key };
        async Task<TradeOrderDto> SubmitAsync()
        {
            await using var submitScope = _fixture.Factory.Services.CreateAsyncScope();
            return await submitScope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>()
                .CreateOrderAsync(buyer.UserId, request);
        }
        var results = await Task.WhenAll(SubmitAsync(), SubmitAsync());
        Assert.Equal(results[0].Id, results[1].Id);
        db.ChangeTracker.Clear();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var execution = await orders.GetInstantExecutionAsync(buyer.UserId, key);
        Assert.NotNull(execution);
        Assert.Equal(TradeOrderStatus.Cancelled, execution!.Order.Status);
        Assert.Equal(0m, execution.SettledBaseQuantity);
        Assert.Equal(0m, execution.UnsettledBaseQuantity);
        Assert.Equal(1, await db.TradeOrders.CountAsync(x => x.OwnerId == buyer.UserId && x.MarketplacePairId == pair.Id));
        var wallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.QuoteAccountId);
        Assert.Equal(100m, wallet.AvailableBalance);
        Assert.Equal(0m, wallet.HeldBalance);
    }

    [DatabaseIntegrationFact]
    public async Task Maintenance_cycles_recover_committed_match_and_expire_hold_without_duplicate_posting()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var pair = await CreatePairAsync(operations, "USDC", "EUR");
        var seller = await CreateApprovedTraderAsync(db, "worker-seller", "USDC", "EUR", 2m, 0m);
        var buyer = await CreateApprovedTraderAsync(db, "worker-buyer", "USDC", "EUR", 0m, 100m);
        var waiting = await CreateApprovedTraderAsync(db, "worker-waiting", "USDC", "EUR", 0m, 50m);
        await orders.CreateOrderAsync(seller.UserId, LimitOrder(pair.Id, TradeOrderSide.Sell, 2m, 10m));
        var failing = new MarketplaceOrderService(db, reservations,
            new MarketplaceMatchingEngine(db, new FailingSettlement()), NullLogger<MarketplaceOrderService>.Instance);
        var key = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.CreateOrderAsync(buyer.UserId,
            LimitOrder(pair.Id, TradeOrderSide.Buy, 3m, 10m) with
            { TimeInForce = TradeOrderTimeInForce.ImmediateOrCancel, ClientRequestId = key }));
        db.ChangeTracker.Clear();
        var expired = await orders.CreateOrderAsync(waiting.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 5m));
        db.ChangeTracker.Clear();
        var row = await db.TradeOrders.SingleAsync(x => x.Id == expired.Id);
        row.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var scopes = _fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>();
        var config = new ConfigurationBuilder().Build();
        using var first = new MarketplaceMaintenanceWorker(scopes, config, NullLogger<MarketplaceMaintenanceWorker>.Instance);
        using var second = new MarketplaceMaintenanceWorker(scopes, config, NullLogger<MarketplaceMaintenanceWorker>.Instance);
        // Simulate two API replicas plus a later maintenance retry.
        await Task.WhenAll(first.RunCycleAsync(CancellationToken.None), second.RunCycleAsync(CancellationToken.None));
        await first.RunCycleAsync(CancellationToken.None);

        db.ChangeTracker.Clear();
        var execution = await orders.GetInstantExecutionAsync(buyer.UserId, key);
        Assert.NotNull(execution);
        Assert.Equal(2m, execution!.SettledBaseQuantity);
        Assert.Equal(20m, execution.SettledQuoteQuantity);
        Assert.Equal(0m, execution.UnsettledBaseQuantity);
        var trade = await db.Trades.AsNoTracking().SingleAsync(x => x.MarketplacePairId == pair.Id);
        Assert.Equal(TradeStatus.Completed, trade.Status);
        Assert.Equal(2, await db.LedgerTransactions.CountAsync(x => x.IdempotencyScope == "MarketplaceSettlement" &&
            x.ContextEntityType == nameof(TradeMatch) && x.ContextEntityId == trade.TradeMatchId));
        Assert.Equal(TradeOrderStatus.Expired, (await orders.GetOrderAsync(waiting.UserId, expired.Id)).Status);
        var held = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == waiting.QuoteAccountId);
        Assert.Equal(50m, held.AvailableBalance);
        Assert.Equal(0m, held.HeldBalance);
        var paid = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.QuoteAccountId);
        Assert.Equal(80m, paid.AvailableBalance);
        Assert.Equal(0m, paid.HeldBalance);
    }

    private sealed class FailingSettlement : IMarketplaceSettlementService
    {
        public Task SettleMatchAsync(Guid tradeMatchId, CancellationToken ct = default) =>
            Task.FromException(new InvalidOperationException("Simulated settlement failure."));
    }

    private sealed class HouseAssessmentRateProvider : KorridorX.Providers.Fx.IFxRateProvider
    {
        public string ProviderCode => "Blaaiz";
        public string ConnectionKey => "test-connection";
        public bool IsAvailable => true;
        public int Calls { get; private set; }
        public decimal Rate { get; set; } = 1460m;
        public bool Stale { get; set; }
        public Task<KorridorX.Providers.Fx.FxProviderRate> GetRateAsync(string sourceCurrencyCode,
            string destinationCurrencyCode, string? providerRateId = null, CancellationToken ct = default)
        {
            Calls++;
            var now = DateTime.UtcNow;
            return Task.FromResult(new KorridorX.Providers.Fx.FxProviderRate(sourceCurrencyCode, destinationCurrencyCode,
                Rate, providerRateId!, Stale ? now.AddMinutes(-5) : now, now, now, ConnectionKey, Guid.NewGuid(), true, false));
        }
    }

    private sealed class HouseAssessmentLiquidity : KorridorX.Services.Providers.IProviderPayoutLiquidityService
    {
        public int Calls { get; private set; }
        public decimal RequiredAmount { get; private set; }
        public string? WalletId { get; private set; }
        public decimal Balance { get; set; } = 20000m;
        public Task EnsureAvailableAsync(string providerCode, string currencyCode, decimal requiredAmount,
            string? preferredProviderWalletId = null, CancellationToken ct = default)
        {
            Calls++; RequiredAmount = requiredAmount; WalletId = preferredProviderWalletId;
            Assert.Equal("Blaaiz", providerCode); Assert.Equal("NGN", currencyCode);
            KorridorX.Services.Providers.ProviderPayoutLiquidityPolicy.EnsureSufficient(
                new("test-wallet", "NGN", Balance, true), preferredProviderWalletId!, currencyCode, requiredAmount);
            return Task.CompletedTask;
        }
    }

    [DatabaseIntegrationFact]
    public async Task Send_liquidity_preview_uses_resting_bids_without_mutating_funds()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var pair = await CreatePairAsync(operations, "USD", "NGN");
        var sender = await CreateApprovedTraderAsync(db, "send-preview-sender", "USD", "NGN", 12m, 0m);
        var buyer = await CreateApprovedTraderAsync(db, "send-preview-buyer", "USD", "NGN", 0m, 20000m);
        var bid = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 10m, 1480m));
        db.ChangeTracker.Clear();
        var profile = await db.CustomerProfiles.SingleAsync(x => x.UserId == sender.UserId);
        var quote = new KorridorX.Models.Fx.TransferQuote
        {
            CustomerProfileId = profile.Id, SourceCurrencyCode = "USD", DestinationCurrencyCode = "NGN",
            SourceCountryCode = "US", DestinationCountryCode = "NG", SourceAmount = 10m,
            DestinationAmount = 14500m, ProviderRate = 1460m, CustomerRate = 1450m,
            FeeAmount = 1m, FeeCurrencyCode = "USD", TotalPayableAmount = 11m,
            IsUsed = true, UsedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
        };
        var transfer = new KorridorX.Models.Transfers.Transfer
        {
            Reference = TestReference("SEND"), CustomerProfileId = profile.Id,
            TransferQuoteId = quote.Id, SourceFinancialAccountId = sender.BaseAccountId,
            TransferType = TransferType.ConsumerToConsumer, SourceCurrencyCode = "USD", DestinationCurrencyCode = "NGN",
            SourceCountryCode = "US", DestinationCountryCode = "NG", SourceAmount = 10m,
            DestinationAmount = 14500m, ProviderRate = 1460m, CustomerRate = 1450m,
            FeeAmount = 1m, FeeCurrencyCode = "USD", TotalPayableAmount = 11m,
            Status = TransferStatus.PaymentReceived, RiskDecision = RiskDecision.Allow,
            PaymentReceivedAt = DateTime.UtcNow
        };
        db.TransferQuotes.Add(quote);
        db.Transfers.Add(transfer);
        await db.SaveChangesAsync();
        var hold = await reservations.ReserveAsync(sender.BaseAccountId, FinancialReservationType.Transfer,
            nameof(KorridorX.Models.Transfers.Transfer), transfer.Id, 11m, sender.UserId);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var ledgerCount = await db.LedgerTransactions.CountAsync();
        var orderCount = await db.TradeOrders.CountAsync();
        var tradeCount = await db.Trades.CountAsync();
        var reservationCount = await db.FinancialReservations.CountAsync();
        var result = await KorridorX.Services.Treasury.SendLiquidityPreviewService.PreviewAsync(db, transfer.Id, 50m, 100m);
        Assert.NotNull(result);
        Assert.Equal("IndicativeCandidate", result!.Assessment.Outcome);
        Assert.Equal(14800m, result.Assessment.EstimatedGrossProceeds);
        Assert.Equal(150m, result.Assessment.EstimatedNetUplift);
        Assert.Equal(14500m, result.RecipientAmount);
        Assert.False(result.ExecutionAllowed);
        Assert.False(result.ProviderLiquidityVerified);
        // The execution assessment uses fresh provider reads, not the saved quote.
        // No live network calls: both dependencies below are test doubles.
        var config = new KorridorX.Models.Fx.FxProviderRateConfiguration
        {
            MarketplacePairId = pair.Id, SourceCurrencyCode = "USD", DestinationCurrencyCode = "NGN",
            ProviderCode = "Blaaiz", ProviderRateId = "test-rate", IsActive = true,
            ActivatedConnectionKey = "test-connection", ScheduleMode = "Disabled"
        };
        db.FxProviderRateConfigurations.Add(config);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var live = new HouseAssessmentRateProvider();
        var liquidity = new HouseAssessmentLiquidity();
        var gate = new KorridorX.Services.Treasury.HouseSendExecutionAssessmentService(db, new[] { live }, liquidity);
        var current = await gate.AssessAsync(transfer.Id, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("CurrentChecksPassed", current.Outcome);
        Assert.Equal(150m, current.WorstCaseNetUplift);
        Assert.True(current.ProviderWalletChecked); Assert.False(current.ExecutionAllowed);
        Assert.Equal(1, live.Calls); Assert.Equal(1, liquidity.Calls);
        Assert.Equal(14525m, liquidity.RequiredAmount); Assert.Equal("test-wallet", liquidity.WalletId);
        live.Rate = 1470m;
        var worse = await gate.AssessAsync(transfer.Id, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("CurrentRateNotFavourable", worse.Outcome);
        Assert.Equal(1, liquidity.Calls);
        live.Rate = 1460m; liquidity.Balance = 14524m;
        var low = await gate.AssessAsync(transfer.Id, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("ProviderOrAssessmentUnavailable", low.Outcome);
        Assert.False(low.ExecutionAllowed); Assert.False(low.ProviderWalletChecked);
        liquidity.Balance = 20000m;
        live.Stale = true;
        var stale = await gate.AssessAsync(transfer.Id, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("CurrentRateNotVerified", stale.Outcome);
        Assert.Equal(2, liquidity.Calls);
        live.Stale = false;
        // Disable the fixture-only config before later scenarios run.
        var configRow = await db.FxProviderRateConfigurations.SingleAsync(x => x.Id == config.Id);
        configRow.IsActive = false;
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var absent = await gate.AssessAsync(transfer.Id, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("NoEligibleCandidate", absent.Outcome);
        Assert.Equal(4, live.Calls); Assert.Equal(2, liquidity.Calls);
        Assert.Equal(ledgerCount, await db.LedgerTransactions.CountAsync());
        Assert.Equal(orderCount, await db.TradeOrders.CountAsync());
        Assert.Equal(tradeCount, await db.Trades.CountAsync());
        Assert.Equal(reservationCount, await db.FinancialReservations.CountAsync());
        Assert.Equal(10m, (await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == bid.Id)).RemainingQuantity);
        Assert.Equal(11m, (await db.FinancialReservations.AsNoTracking().SingleAsync(x => x.Id == hold.Id)).RemainingAmount);
        Assert.Equal(11m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId)).HeldBalance);
        Assert.Equal(14800m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.QuoteAccountId)).HeldBalance);
        Assert.Equal(TransferStatus.PaymentReceived, (await db.Transfers.AsNoTracking().SingleAsync(x => x.Id == transfer.Id)).Status);
        Assert.False(await db.Payouts.AnyAsync(x => x.TransferId == transfer.Id));
        var blocked = await KorridorX.Services.Treasury.SendLiquidityPreviewService.PreviewAsync(db, transfer.Id, 201m, 100m);
        Assert.Equal("InsufficientBenefit", blocked!.Assessment.Outcome);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [DatabaseIntegrationFact]
    public async Task House_send_order_reserves_and_settles_only_company_funds_with_durable_transfer_link()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var matching = scope.ServiceProvider.GetRequiredService<IMarketplaceMatchingEngine>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var pair = await CreatePairAsync(operations, "USD", "GBP");
        var sender = await CreateApprovedTraderAsync(db, "house-send-sender", "USD", "GBP", 12m, 0m);
        var buyer = await CreateApprovedTraderAsync(db, "house-send-buyer", "USD", "GBP", 0m, 20m);
        var bid = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 10m, 0.85m));
        db.ChangeTracker.Clear();
        var profile = await db.CustomerProfiles.SingleAsync(x => x.UserId == sender.UserId);
        var quote = new KorridorX.Models.Fx.TransferQuote
        {
            CustomerProfileId = profile.Id, SourceCurrencyCode = "USD", DestinationCurrencyCode = "GBP",
            SourceCountryCode = "US", DestinationCountryCode = "GB", SourceAmount = 10m,
            DestinationAmount = 7.90m, ProviderRate = 0.80m, CustomerRate = 0.79m,
            FeeAmount = 1m, FeeCurrencyCode = "USD", TotalPayableAmount = 11m,
            IsUsed = true, UsedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
        };
        var transfer = new KorridorX.Models.Transfers.Transfer
        {
            Reference = TestReference("HOUSE-SEND"), CustomerProfileId = profile.Id,
            TransferQuoteId = quote.Id, SourceFinancialAccountId = sender.BaseAccountId,
            TransferType = TransferType.ConsumerToConsumer, SourceCurrencyCode = "USD", DestinationCurrencyCode = "GBP",
            SourceCountryCode = "US", DestinationCountryCode = "GB", SourceAmount = 10m,
            DestinationAmount = 7.90m, ProviderRate = 0.80m, CustomerRate = 0.79m,
            FeeAmount = 1m, FeeCurrencyCode = "USD", TotalPayableAmount = 11m,
            Status = TransferStatus.PaymentReceived, RiskDecision = RiskDecision.Allow,
            PaymentReceivedAt = DateTime.UtcNow
        };
        db.TransferQuotes.Add(quote); db.Transfers.Add(transfer);
        await db.SaveChangesAsync();
        var customerHold = await reservations.ReserveAsync(sender.BaseAccountId, FinancialReservationType.Transfer,
            nameof(KorridorX.Models.Transfers.Transfer), transfer.Id, 11m, sender.UserId);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var orderId = KorridorX.Services.Treasury.HouseSendOrderStagingService.OrderIdForTransfer(transfer.Id);
        var absent = await KorridorX.Services.Treasury.HouseSendOrderRecoveryService.InspectAsync(db, transfer.Id);
        Assert.Equal("NoOrder", absent.Outcome);
        Assert.False(absent.ExecutionAllowed); Assert.False(absent.HasVerifiedNoExposure);
        var orderCount = await db.TradeOrders.CountAsync();
        var ledgerCount = await db.LedgerTransactions.CountAsync();
        var unavailable = await KorridorX.Services.Treasury.HouseSendOrderStagingService.StageAsync(db, reservations, transfer.Id, 0.05m, 0.10m);
        // No house accounts have been provisioned by the marketplace fixtures.
        Assert.Equal("HouseAccountsNotEligible", unavailable.Outcome);
        Assert.Equal(orderCount, await db.TradeOrders.CountAsync());
        Assert.Equal(ledgerCount, await db.LedgerTransactions.CountAsync());
        var source = KorridorX.Services.Treasury.HouseAccountProvisioningRules.CreateZeroBalanceAccount("USD", sender.UserId);
        var destination = KorridorX.Services.Treasury.HouseAccountProvisioningRules.CreateZeroBalanceAccount("GBP", sender.UserId);
        // Synthetic prefunded house position in this disposable test database only.
        source.SettledBalance = source.AvailableBalance = 9m;
        db.FinancialAccounts.AddRange(source, destination);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var insufficient = await KorridorX.Services.Treasury.HouseSendOrderStagingService.StageAsync(db, reservations, transfer.Id, 0.05m, 0.10m);
        Assert.Equal("InsufficientHouseFunds", insufficient.Outcome);
        Assert.Equal(orderCount, await db.TradeOrders.CountAsync());
        Assert.Equal(ledgerCount, await db.LedgerTransactions.CountAsync());
        var funded = await db.FinancialAccounts.SingleAsync(x => x.Id == source.Id);
        funded.SettledBalance = funded.AvailableBalance = 12m;
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var staged = await KorridorX.Services.Treasury.HouseSendOrderStagingService.StageAsync(db, reservations, transfer.Id, 0.05m, 0.10m);
        Assert.True(staged.Created); Assert.Equal(orderId, staged.OrderId);
        var row = await db.TradeOrders.AsNoTracking().Include(x => x.Reservation).SingleAsync(x => x.Id == orderId);
        Assert.Equal(FinancialAccountOwnerType.Treasury, row.OwnerType);
        Assert.Equal(TradeOrderTimeInForce.ImmediateOrCancel, row.TimeInForce);
        Assert.Equal(0.85m, row.LimitPrice);
        Assert.Equal(source.Id, row.BaseFinancialAccountId);
        Assert.Equal(destination.Id, row.QuoteFinancialAccountId);
        Assert.Equal(transfer.Id, row.Reservation!.ContextEntityId);
        Assert.Equal(nameof(KorridorX.Models.Transfers.Transfer), row.Reservation.ContextEntityType);
        Assert.Equal(10m, row.Reservation.RemainingAmount);
        Assert.Equal(2m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        var replay = await KorridorX.Services.Treasury.HouseSendOrderStagingService.StageAsync(db, reservations, transfer.Id, 0.05m, 0.10m);
        Assert.Equal("AlreadyStaged", replay.Outcome); Assert.False(replay.Created); Assert.Equal(orderId, replay.OrderId);
        Assert.Equal(orderCount + 1, await db.TradeOrders.CountAsync());
        Assert.Equal(ledgerCount + 1, await db.LedgerTransactions.CountAsync());
        var book = await orders.GetOrderBookAsync(pair.Id);
        Assert.Empty(book.Asks);
        var waiting = await KorridorX.Services.Treasury.HouseSendOrderRecoveryService.InspectAsync(db, transfer.Id);
        Assert.Equal("AwaitingOrderClosure", waiting.Outcome);
        Assert.Equal(10m, waiting.RemainingHold); Assert.False(waiting.HasVerifiedNoExposure);
        // Exercise existing matching and two-leg ledger settlement in the test only.
        Assert.Equal(1, await matching.MatchOrderAsync(orderId));
        db.ChangeTracker.Clear();
        var match = await db.TradeMatches.AsNoTracking().SingleAsync(x => x.SellOrderId == orderId && x.BuyOrderId == bid.Id);
        var trade = await db.Trades.AsNoTracking().SingleAsync(x => x.TradeMatchId == match.Id);
        Assert.Equal(TradeStatus.Completed, trade.Status);
        Assert.NotNull(trade.BaseLedgerTransactionId); Assert.NotNull(trade.QuoteLedgerTransactionId);
        Assert.Equal(2m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).SettledBalance);
        Assert.Equal(0m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).HeldBalance);
        Assert.Equal(8.50m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id)).AvailableBalance);
        Assert.Equal(10m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == buyer.BaseAccountId)).AvailableBalance);
        Assert.Equal(11m, (await db.FinancialReservations.AsNoTracking().SingleAsync(x => x.Id == customerHold.Id)).RemainingAmount);
        Assert.Equal(11m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId)).HeldBalance);
        var unchanged = await db.Transfers.AsNoTracking().SingleAsync(x => x.Id == transfer.Id);
        Assert.Equal(TransferStatus.PaymentReceived, unchanged.Status); Assert.Equal(7.90m, unchanged.DestinationAmount);
        Assert.False(await db.Payouts.AnyAsync(x => x.TransferId == transfer.Id));
        var settledLedgerCount = await db.LedgerTransactions.CountAsync();
        var afterSettlement = await KorridorX.Services.Treasury.HouseSendOrderStagingService.StageAsync(db, reservations, transfer.Id, 0.05m, 0.10m);
        Assert.False(afterSettlement.Created); Assert.Equal(orderId, afterSettlement.OrderId);
        Assert.Equal(settledLedgerCount, await db.LedgerTransactions.CountAsync());
        var full = await KorridorX.Services.Treasury.HouseSendOrderRecoveryService.InspectAsync(db, transfer.Id);
        Assert.Equal("FullySettled", full.Outcome);
        Assert.Equal(10m, full.MatchedBase); Assert.Equal(10m, full.SettledBase);
        Assert.Equal(8.50m, full.SettledQuote); Assert.Equal(0m, full.RemainingHold);
        Assert.False(full.ExecutionAllowed); Assert.False(full.HasVerifiedNoExposure);
        Assert.Equal(settledLedgerCount, await db.LedgerTransactions.CountAsync());
        // Simulate a reversed leg in the disposable fixture: completion flags alone must not pass.
        var ledger = await db.LedgerTransactions.SingleAsync(x => x.Id == trade.BaseLedgerTransactionId);
        ledger.Status = LedgerTransactionStatus.Reversed;
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var inconsistent = await KorridorX.Services.Treasury.HouseSendOrderRecoveryService.InspectAsync(db, transfer.Id);
        Assert.Equal("RequiresReconciliation", inconsistent.Outcome);
        Assert.False(inconsistent.HasVerifiedNoExposure); Assert.False(inconsistent.ExecutionAllowed);
        ledger = await db.LedgerTransactions.SingleAsync(x => x.Id == trade.BaseLedgerTransactionId);
        ledger.Status = LedgerTransactionStatus.Posted;
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();

        // Use the same pair and house accounts in this collection-scoped fixture.
        // The house has 2 USD left after the first execution. New Send holds are independent.
        var nextSender = await CreateApprovedTraderAsync(db, "house-recovery-sender", "USD", "GBP", 12m, 0m);
        db.ChangeTracker.Clear();
        var nextProfileId = await db.CustomerProfiles.Where(x => x.UserId == nextSender.UserId).Select(x => x.Id).SingleAsync();
        async Task<Guid> FundSendAsync(decimal quantity)
        {
            var q = new KorridorX.Models.Fx.TransferQuote
            {
                CustomerProfileId = nextProfileId, SourceCurrencyCode = "USD", DestinationCurrencyCode = "GBP",
                SourceCountryCode = "US", DestinationCountryCode = "GB", SourceAmount = quantity,
                DestinationAmount = quantity * 0.79m, ProviderRate = 0.80m, CustomerRate = 0.79m,
                FeeCurrencyCode = "USD", TotalPayableAmount = quantity,
                IsUsed = true, UsedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            };
            var send = new KorridorX.Models.Transfers.Transfer
            {
                Reference = TestReference("HOUSE-RECOVERY"), CustomerProfileId = nextProfileId,
                TransferQuoteId = q.Id, SourceFinancialAccountId = nextSender.BaseAccountId,
                TransferType = TransferType.ConsumerToConsumer, SourceCurrencyCode = "USD", DestinationCurrencyCode = "GBP",
                SourceCountryCode = "US", DestinationCountryCode = "GB", SourceAmount = quantity,
                DestinationAmount = q.DestinationAmount, ProviderRate = q.ProviderRate, CustomerRate = q.CustomerRate,
                FeeCurrencyCode = "USD", TotalPayableAmount = quantity,
                Status = TransferStatus.PaymentReceived, RiskDecision = RiskDecision.Allow, PaymentReceivedAt = DateTime.UtcNow
            };
            db.TransferQuotes.Add(q); db.Transfers.Add(send); await db.SaveChangesAsync();
            await reservations.ReserveAsync(nextSender.BaseAccountId, FinancialReservationType.Transfer,
                nameof(KorridorX.Models.Transfers.Transfer), send.Id, quantity, nextSender.UserId);
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            return send.Id;
        }
        var partialTransfer = await FundSendAsync(2m);
        var resting = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 2m, 0.85m));
        db.ChangeTracker.Clear();
        var partialStage = await KorridorX.Services.Treasury.HouseSendOrderStagingService.StageAsync(db, reservations, partialTransfer, 0m, 0.01m);
        Assert.True(partialStage.Created);
        // Depth changes after staging. One unit can match, the other must be released.
        await orders.CancelOrderAsync(buyer.UserId, resting.Id);
        await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 1m, 0.85m));
        db.ChangeTracker.Clear();
        var partialOrderId = partialStage.OrderId!.Value;
        var failingMatcher = new MarketplaceMatchingEngine(db, new FailingSettlement());
        await Assert.ThrowsAsync<InvalidOperationException>(() => failingMatcher.MatchOrderAsync(partialOrderId));
        db.ChangeTracker.Clear();
        await orders.CancelOrderForOwnerAsync(FinancialAccountOwnerType.Treasury,
            KorridorX.Services.Treasury.HouseAccountProvisioningRules.TreasuryOwnerId, null, partialOrderId);
        db.ChangeTracker.Clear();
        var pending = await KorridorX.Services.Treasury.HouseSendOrderRecoveryService.InspectAsync(db, partialTransfer);
        Assert.Equal("AwaitingSettlement", pending.Outcome);
        Assert.Equal(1m, pending.MatchedBase); Assert.Equal(0m, pending.SettledBase);
        Assert.Equal(1m, pending.RemainingHold); Assert.False(pending.HasVerifiedNoExposure);
        var pendingMatch = await db.TradeMatches.AsNoTracking().SingleAsync(x => x.SellOrderId == partialOrderId);
        await scope.ServiceProvider.GetRequiredService<IMarketplaceSettlementService>().SettleMatchAsync(pendingMatch.Id);
        db.ChangeTracker.Clear();
        var partial = await KorridorX.Services.Treasury.HouseSendOrderRecoveryService.InspectAsync(db, partialTransfer);
        Assert.Equal("ClosedPartiallySettled", partial.Outcome);
        Assert.Equal(1m, partial.SettledBase); Assert.Equal(0.85m, partial.SettledQuote);
        Assert.Equal(0m, partial.RemainingHold); Assert.False(partial.HasVerifiedNoExposure);
        Assert.False(partial.ExecutionAllowed);

        var noFillTransfer = await FundSendAsync(1m);
        var lastBid = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 1m, 0.85m));
        db.ChangeTracker.Clear();
        var noFillStage = await KorridorX.Services.Treasury.HouseSendOrderStagingService.StageAsync(db, reservations, noFillTransfer, 0m, 0.01m);
        Assert.True(noFillStage.Created);
        await orders.CancelOrderAsync(buyer.UserId, lastBid.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(0, await matching.MatchOrderAsync(noFillStage.OrderId!.Value));
        await orders.CancelOrderForOwnerAsync(FinancialAccountOwnerType.Treasury,
            KorridorX.Services.Treasury.HouseAccountProvisioningRules.TreasuryOwnerId, null, noFillStage.OrderId.Value);
        db.ChangeTracker.Clear();
        var unused = await KorridorX.Services.Treasury.HouseSendOrderRecoveryService.InspectAsync(db, noFillTransfer);
        Assert.Equal("ClosedUnfilled", unused.Outcome);
        Assert.True(unused.HasVerifiedNoExposure); Assert.False(unused.ExecutionAllowed);
        Assert.Equal(0m, unused.MatchedBase); Assert.Equal(0m, unused.SettledBase); Assert.Equal(0m, unused.RemainingHold);
        Assert.Equal(3m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == nextSender.BaseAccountId)).HeldBalance);
        Assert.False(await db.Payouts.AnyAsync(x => x.TransferId == partialTransfer || x.TransferId == noFillTransfer));
    }

    [DatabaseIntegrationFact]
    public async Task Assessed_house_routing_executes_once_and_recovers_interrupted_orders_without_payout()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var matching = scope.ServiceProvider.GetRequiredService<IMarketplaceMatchingEngine>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var pair = await CreatePairAsync(operations, "EUR", "NGN");
        var sender = await CreateApprovedTraderAsync(db, "route-sender", "EUR", "NGN", 40m, 20000m);
        var buyer = await CreateApprovedTraderAsync(db, "route-buyer", "EUR", "NGN", 0m, 60000m);
        var bid = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 30m, 1480m));
        db.ChangeTracker.Clear();
        var profileId = await db.CustomerProfiles.Where(x => x.UserId == sender.UserId).Select(x => x.Id).SingleAsync();
        var config = new KorridorX.Models.Fx.FxProviderRateConfiguration
        {
            MarketplacePairId = pair.Id, SourceCurrencyCode = "EUR", DestinationCurrencyCode = "NGN",
            ProviderCode = "Blaaiz", ProviderRateId = "test-rate", IsActive = true,
            ActivatedConnectionKey = "test-connection", ScheduleMode = "Disabled"
        };
        var source = KorridorX.Services.Treasury.HouseAccountProvisioningRules.CreateZeroBalanceAccount("EUR", sender.UserId);
        var destination = await db.FinancialAccounts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.OwnerType == FinancialAccountOwnerType.Treasury &&
            x.OwnerId == KorridorX.Services.Treasury.HouseAccountProvisioningRules.TreasuryOwnerId &&
            x.AccountType == FinancialAccountType.House && x.AssetCode == "NGN" && !x.IsDeleted);
        if (destination is null)
        {
            destination = KorridorX.Services.Treasury.HouseAccountProvisioningRules.CreateZeroBalanceAccount("NGN", sender.UserId);
            db.FinancialAccounts.Add(destination);
        }
        var initialDestinationBalance = destination.AvailableBalance;
        source.SettledBalance = source.AvailableBalance = 30m;
        db.FinancialAccounts.Add(source);
        db.FxProviderRateConfigurations.Add(config);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        async Task<Guid> FundAsync()
        {
            var quote = new KorridorX.Models.Fx.TransferQuote
            {
                CustomerProfileId = profileId, SourceCurrencyCode = "EUR", DestinationCurrencyCode = "NGN",
                SourceCountryCode = "FR", DestinationCountryCode = "NG", SourceAmount = 10m,
                DestinationAmount = 14500m, ProviderRate = 1460m, CustomerRate = 1450m,
                FeeAmount = 1m, FeeCurrencyCode = "EUR", TotalPayableAmount = 11m,
                IsUsed = true, UsedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            };
            var transfer = new KorridorX.Models.Transfers.Transfer
            {
                Reference = TestReference("ROUTE"), CustomerProfileId = profileId, TransferQuoteId = quote.Id,
                SourceFinancialAccountId = sender.BaseAccountId, TransferType = TransferType.ConsumerToConsumer,
                SourceCurrencyCode = "EUR", DestinationCurrencyCode = "NGN", SourceCountryCode = "FR", DestinationCountryCode = "NG",
                SourceAmount = 10m, DestinationAmount = 14500m, ProviderRate = 1460m, CustomerRate = 1450m,
                FeeAmount = 1m, FeeCurrencyCode = "EUR", TotalPayableAmount = 11m,
                Status = TransferStatus.PaymentReceived, RiskDecision = RiskDecision.Allow, PaymentReceivedAt = DateTime.UtcNow
            };
            db.TransferQuotes.Add(quote); db.Transfers.Add(transfer); await db.SaveChangesAsync();
            await reservations.ReserveAsync(sender.BaseAccountId, FinancialReservationType.Transfer,
                nameof(KorridorX.Models.Transfers.Transfer), transfer.Id, 11m, sender.UserId);
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            return transfer.Id;
        }
        var live = new HouseAssessmentRateProvider();
        var liquidity = new HouseAssessmentLiquidity();
        var gate = new KorridorX.Services.Treasury.HouseSendExecutionAssessmentService(db, new[] { live }, liquidity);
        KorridorX.Services.Treasury.HouseSendRoutingCoordinator Coordinator(IMarketplaceMatchingEngine engine) =>
            new(db, gate, reservations, engine, orders,
                NullLogger<KorridorX.Services.Treasury.HouseSendRoutingCoordinator>.Instance);
        var first = await FundAsync();
        live.Rate = 1470m;
        var rejected = await Coordinator(matching).ExecuteAsync(first, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("CurrentRateNotFavourable", rejected.Outcome);
        Assert.Equal("NoOrder", rejected.Recovery!.Outcome);
        Assert.False(rejected.PayoutAuthorized);
        Assert.False(await db.TradeOrders.AnyAsync(x => x.Id == KorridorX.Services.Treasury.HouseSendOrderStagingService.OrderIdForTransfer(first)));
        live.Rate = 1460m;
        var settled = await Coordinator(matching).ExecuteAsync(first, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("FullySettled", settled.Recovery!.Outcome);
        Assert.Equal(10m, settled.Recovery.SettledBase); Assert.Equal(14800m, settled.Recovery.SettledQuote);
        Assert.False(settled.PayoutAuthorized); Assert.False(settled.Interrupted);
        var calls = live.Calls;
        var repeat = await Coordinator(matching).ExecuteAsync(first, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("ExistingOrderOrTransferState", repeat.Outcome);
        Assert.Equal("FullySettled", repeat.Recovery!.Outcome); Assert.Equal(calls, live.Calls);
        var second = await FundAsync();
        var pending = await Coordinator(new MarketplaceMatchingEngine(db, new FailingSettlement()))
            .ExecuteAsync(second, "test-wallet", 50m, 100m, 25m);
        Assert.True(pending.Interrupted); Assert.Equal("AwaitingSettlement", pending.Recovery!.Outcome);
        Assert.Equal(10m, pending.Recovery.RemainingHold); Assert.False(pending.HasVerifiedNoExposure);
        calls = live.Calls;
        var pendingReplay = await Coordinator(matching).ExecuteAsync(second, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("AwaitingSettlement", pendingReplay.Recovery!.Outcome); Assert.Equal(calls, live.Calls);
        var pendingMatch = await db.TradeMatches.AsNoTracking().SingleAsync(x => x.SellOrderId == pending.Recovery.OrderId);
        await scope.ServiceProvider.GetRequiredService<IMarketplaceSettlementService>().SettleMatchAsync(pendingMatch.Id);
        db.ChangeTracker.Clear();
        Assert.Equal("FullySettled", (await Coordinator(matching).ExecuteAsync(second, "test-wallet", 50m, 100m, 25m)).Recovery!.Outcome);
        // New best maker is the original sender: a race after staging must not execute it
        // or skip its price priority to trade a lower bid. Close with no exposure instead.
        var third = await FundAsync();
        var raced = new CallbackMatcher(async (id, ct) =>
        {
            await orders.CreateOrderAsync(sender.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 10m, 1490m), ct);
            db.ChangeTracker.Clear();
            return await matching.MatchOrderAsync(id, ct);
        });
        var unused = await Coordinator(raced).ExecuteAsync(third, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("ClosedUnfilled", unused.Recovery!.Outcome);
        Assert.True(unused.HasVerifiedNoExposure); Assert.False(unused.PayoutAuthorized);
        Assert.Equal(10m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        Assert.Equal(0m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).HeldBalance);
        Assert.Equal(initialDestinationBalance + 29600m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id)).AvailableBalance);
        Assert.Equal(10m, (await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == bid.Id)).RemainingQuantity);
        Assert.Equal(33m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId)).HeldBalance);
        var ids = new[] { first, second, third };
        Assert.Equal(3, await db.Transfers.CountAsync(x => ids.Contains(x.Id) && x.Status == TransferStatus.PaymentReceived && x.DestinationAmount == 14500m));
        Assert.False(await db.Payouts.AnyAsync(x => x.TransferId.HasValue && ids.Contains(x.TransferId.Value)));
    }

    [DatabaseIntegrationFact]
    public async Task Pinned_house_routing_requires_exact_pending_payout_and_stops_before_matching_if_attempt_exists()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orders = scope.ServiceProvider.GetRequiredService<IMarketplaceOrderService>();
        var operations = scope.ServiceProvider.GetRequiredService<IMarketplaceOperationsService>();
        var matching = scope.ServiceProvider.GetRequiredService<IMarketplaceMatchingEngine>();
        var reservations = scope.ServiceProvider.GetRequiredService<IFinancialReservationService>();
        var pair = await CreatePairAsync(operations, "CAD", "NGN");
        var sender = await CreateApprovedTraderAsync(db, "pin-sender", "CAD", "NGN", 40m, 20000m);
        var buyer = await CreateApprovedTraderAsync(db, "pin-buyer", "CAD", "NGN", 0m, 60000m);
        var firstBid = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 4m, 1480m));
        var bid = await orders.CreateOrderAsync(buyer.UserId, LimitOrder(pair.Id, TradeOrderSide.Buy, 26m, 1480m));
        db.ChangeTracker.Clear();
        var profileId = await db.CustomerProfiles.Where(x => x.UserId == sender.UserId).Select(x => x.Id).SingleAsync();
        var config = new KorridorX.Models.Fx.FxProviderRateConfiguration
        {
            MarketplacePairId = pair.Id, SourceCurrencyCode = "CAD", DestinationCurrencyCode = "NGN",
            ProviderCode = "Blaaiz", ProviderRateId = "test-rate", IsActive = true,
            ActivatedConnectionKey = "test-connection", ScheduleMode = "Disabled"
        };
        var source = KorridorX.Services.Treasury.HouseAccountProvisioningRules.CreateZeroBalanceAccount("CAD", sender.UserId);
        var destination = await db.FinancialAccounts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.OwnerType == FinancialAccountOwnerType.Treasury &&
            x.OwnerId == KorridorX.Services.Treasury.HouseAccountProvisioningRules.TreasuryOwnerId &&
            x.AccountType == FinancialAccountType.House && x.AssetCode == "NGN" && !x.IsDeleted);
        if (destination is null)
        {
            destination = KorridorX.Services.Treasury.HouseAccountProvisioningRules.CreateZeroBalanceAccount("NGN", sender.UserId);
            db.FinancialAccounts.Add(destination);
        }
        var initialDestinationBalance = destination.AvailableBalance;
        source.SettledBalance = source.AvailableBalance = 30m;
        db.FinancialAccounts.Add(source);
        db.FxProviderRateConfigurations.Add(config);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        async Task<Guid> FundAsync()
        {
            var quote = new KorridorX.Models.Fx.TransferQuote
            {
                CustomerProfileId = profileId, SourceCurrencyCode = "CAD", DestinationCurrencyCode = "NGN",
                SourceCountryCode = "CA", DestinationCountryCode = "NG", SourceAmount = 10m,
                DestinationAmount = 14500m, ProviderRate = 1460m, CustomerRate = 1450m,
                FeeAmount = 1m, FeeCurrencyCode = "CAD", TotalPayableAmount = 11m,
                IsUsed = true, UsedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            };
            var transfer = new KorridorX.Models.Transfers.Transfer
            {
                Reference = TestReference("PINROUTE"), CustomerProfileId = profileId, TransferQuoteId = quote.Id,
                SourceFinancialAccountId = sender.BaseAccountId, TransferType = TransferType.ConsumerToConsumer,
                SourceCurrencyCode = "CAD", DestinationCurrencyCode = "NGN", SourceCountryCode = "CA", DestinationCountryCode = "NG",
                SourceAmount = 10m, DestinationAmount = 14500m, ProviderRate = 1460m, CustomerRate = 1450m,
                FeeAmount = 1m, FeeCurrencyCode = "CAD", TotalPayableAmount = 11m,
                Status = TransferStatus.PaymentReceived, RiskDecision = RiskDecision.Allow, PaymentReceivedAt = DateTime.UtcNow
            };
            db.TransferQuotes.Add(quote); db.Transfers.Add(transfer); await db.SaveChangesAsync();
            await reservations.ReserveAsync(sender.BaseAccountId, FinancialReservationType.Transfer,
                nameof(KorridorX.Models.Transfers.Transfer), transfer.Id, 11m, sender.UserId);
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            return transfer.Id;
        }
        var wallet = new KorridorX.Models.Providers.ProviderWalletConfiguration
        {
            ProviderCode = "BLAAIZ", Environment = "Testing", ProviderWalletId = "test-wallet",
            AssetCode = "NGN", NetworkCode = "", IsActive = true, PayoutEnabled = true,
            VerifiedAt = DateTime.UtcNow, VerifiedConnectionKey = "test-wallet-connection"
        };
        db.ProviderWalletConfigurations.Add(wallet); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        async Task<Guid> PendingPayoutAsync(Guid transferId, bool withPin)
        {
            var payout = new KorridorX.Models.Payments.Payout
            {
                TransferId = transferId, Reference = TestReference("PINPAY"), CurrencyCode = "NGN",
                Amount = 14500m, ProviderCode = "Blaaiz", Status = PayoutStatus.Pending,
                PaymentMethod = PaymentMethod.BankTransfer
            };
            db.Payouts.Add(payout); await db.SaveChangesAsync();
            if (withPin)
            {
                db.ProviderWalletSelections.Add(new KorridorX.Models.Providers.ProviderWalletSelection
                {
                    OperationType = "Payout", OperationId = payout.Id, WalletConfigurationId = wallet.Id,
                    ProviderWalletId = "test-wallet", Purpose = "PAYOUT"
                });
                await db.SaveChangesAsync();
            }
            db.ChangeTracker.Clear(); return payout.Id;
        }
        var live = new HouseAssessmentRateProvider();
        var liquidity = new HouseAssessmentLiquidity();
        var gate = new KorridorX.Services.Treasury.HouseSendExecutionAssessmentService(db, new[] { live }, liquidity);
        KorridorX.Services.Treasury.HouseSendRoutingCoordinator Coordinator(IMarketplaceMatchingEngine engine) =>
            new(db, gate, reservations, engine, orders,
                NullLogger<KorridorX.Services.Treasury.HouseSendRoutingCoordinator>.Instance);
        var first = await FundAsync();
        var firstPayout = await PendingPayoutAsync(first, true);
        async Task CheckNormalDispatchAsync(Guid transferId, Guid payoutId, bool allowed)
        {
            await using var claim = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            await HouseSendDispatchFence.LockTransferAsync(db, transferId, default);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE");
            if (allowed) await HouseSendDispatchFence.EnsureNormalDispatchAllowedAsync(db, transferId, payoutId, default);
            else await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendDispatchFence.EnsureNormalDispatchAllowedAsync(db, transferId, payoutId, default));
            await claim.RollbackAsync();
        }
        await CheckNormalDispatchAsync(first, firstPayout, true); // ordinary transfer without an order
        // Prove that a separate staging scope cannot obtain the same transfer lock
        // while a dispatch claim owns it. Bound the wait in the disposable DB.
        await using (var claim = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
        {
            await HouseSendDispatchFence.LockTransferAsync(db, first, default);
            await using var competingScope = _fixture.Factory.Services.CreateAsyncScope();
            var competing = competingScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await using var competingTx = await competing.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await competing.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '250ms'");
            var blocked = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => HouseSendDispatchFence.LockTransferAsync(competing, first, default));
            Assert.Equal("55P03", blocked.SqlState);
            await competingTx.RollbackAsync();
            await claim.RollbackAsync();
        }
        var noPin = await Coordinator(matching).ExecuteAsync(first, "test-wallet", 50m, 100m, 25m);
        Assert.Equal("NoOrder", noPin.Recovery!.Outcome);
        foreach (var wrong in new[] { (Guid.NewGuid(), "test-wallet", "Testing", "test-wallet-connection"),
            (firstPayout, "wrong-wallet", "Testing", "test-wallet-connection"),
            (firstPayout, "test-wallet", "Production", "test-wallet-connection"),
            (firstPayout, "test-wallet", "Testing", "wrong-connection") })
        {
            var rejected = await Coordinator(matching).ExecutePinnedAsync(first, wrong.Item1, wrong.Item2,
                wrong.Item3, wrong.Item4, 50m, 100m, 25m);
            Assert.Equal("NoOrder", rejected.Recovery!.Outcome);
        }
        Assert.Equal(0, live.Calls); Assert.Equal(0, liquidity.Calls);
        var result = await Coordinator(matching).ExecutePinnedAsync(first, firstPayout, "test-wallet", "Testing",
            "test-wallet-connection", 50m, 100m, 25m);
        Assert.Equal("FullySettled", result.Recovery!.Outcome);
        Assert.Equal(14800m, result.Recovery.SettledQuote); Assert.False(result.PayoutAuthorized);
        var atomicHold = await db.FinancialReservations.AsNoTracking().SingleAsync(x =>
            x.RelatedEntityType == "HouseSendPayoutAccounting" && x.RelatedEntityId == firstPayout);
        Assert.Equal(14800m, atomicHold.Amount); Assert.Equal(14800m, atomicHold.RemainingAmount);
        var atomicReserves = await db.LedgerTransactions.AsNoTracking().Where(x =>
            x.RelatedEntityType == "HouseSendPayoutAccounting" && x.RelatedEntityId == firstPayout &&
            x.Type == LedgerTransactionType.TransferReservation).ToListAsync();
        Assert.Equal(2, atomicReserves.Count); Assert.Equal(14800m, atomicReserves.Sum(x => x.Amount));
        Assert.Contains(atomicReserves, x => x.Amount == 5920m);
        Assert.Contains(atomicReserves, x => x.Amount == 8880m);
        var settledIds = await db.TradeMatches.AsNoTracking().Where(x => x.SellOrderId == result.Recovery.OrderId)
            .Select(x => x.Id).ToListAsync();
        Assert.Equal(2, settledIds.Count);
        var settlement = scope.ServiceProvider.GetRequiredService<IMarketplaceSettlementService>();
        foreach (var settledId in settledIds)
        {
            await settlement.SettleMatchAsync(settledId); db.ChangeTracker.Clear();
        }
        Assert.Equal(2, await db.LedgerTransactions.CountAsync(x =>
            x.RelatedEntityType == "HouseSendPayoutAccounting" && x.RelatedEntityId == firstPayout &&
            x.Type == LedgerTransactionType.TransferReservation));
        Assert.Equal(14800m, (await db.FinancialReservations.AsNoTracking().SingleAsync(x => x.Id == atomicHold.Id)).Amount);
        Assert.Equal(initialDestinationBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id)).AvailableBalance);
        var linked = await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == result.Recovery.OrderId);
        Assert.StartsWith($"KXSEND-{first:N}-", linked.Reference);
        Assert.Equal(56, linked.Reference.Length);
        await CheckNormalDispatchAsync(first, firstPayout, false); // settled exposure cannot fall through
        var exposure = await HouseSendAccountingExposureService.ReadAsync(db, first);
        Assert.NotNull(exposure);
        Assert.Equal("HouseExposureAwaitingPayout", exposure!.AccountingState);
        Assert.Equal(10m, exposure.SettledSource);
        Assert.Equal(14800m, exposure.SettledDestination);
        Assert.Equal(300m, exposure.GrossDestinationDifferenceBeforeCosts);
        Assert.Equal(0m, exposure.CustomerCapturedAmount);
        Assert.False(exposure.CustomerCaptureLedgerVerified);
        Assert.False(exposure.AccountingPosted); Assert.False(exposure.RealizedProfitVerified);
        Assert.False(exposure.PayoutAuthorized);
        var replay = await Coordinator(matching).ExecutePinnedAsync(first, firstPayout, "test-wallet", "Testing",
            "test-wallet-connection", 50m, 100m, 25m);
        Assert.Equal("FullySettled", replay.Recovery!.Outcome); Assert.Equal(1, live.Calls);
        Assert.Equal(PayoutStatus.Pending, (await db.Payouts.AsNoTracking().SingleAsync(x => x.Id == firstPayout)).Status);
        Assert.False(await db.PayoutAttempts.AnyAsync(x => x.PayoutId == firstPayout));
        // A provider attempt appears after staging but before matching. Never
        // execute the linked house order once the payout has entered submission.
        var second = await FundAsync(); var secondPayout = await PendingPayoutAsync(second, true);
        var raced = new CallbackMatcher(async (id, ct) =>
        {
            await CheckNormalDispatchAsync(second, secondPayout, false); // staged open order
            db.PayoutAttempts.Add(new KorridorX.Models.Payments.PayoutAttempt
            { PayoutId = secondPayout, Status = ProviderRequestStatus.Pending });
            await db.SaveChangesAsync(ct); db.ChangeTracker.Clear();
            return await matching.MatchOrderAsync(id, ct);
        });
        var stopped = await Coordinator(raced).ExecutePinnedAsync(second, secondPayout, "test-wallet", "Testing",
            "test-wallet-connection", 50m, 100m, 25m);
        Assert.Equal("ClosedUnfilled", stopped.Recovery!.Outcome); Assert.True(stopped.HasVerifiedNoExposure);
        Assert.False(stopped.PayoutAuthorized);
        await CheckNormalDispatchAsync(second, secondPayout, true); // exact pinned closed unfilled order
        await CheckNormalDispatchAsync(second, Guid.NewGuid(), false); // mismatched payout cannot use fallback
        var unfilledExposure = await HouseSendAccountingExposureService.ReadAsync(db, second);
        Assert.Equal("NoExchangeExposure", unfilledExposure!.AccountingState);
        Assert.Null(unfilledExposure.GrossDestinationDifferenceBeforeCosts);
        var third = await FundAsync(); var thirdPayout = await PendingPayoutAsync(third, false);
        var missing = await Coordinator(matching).ExecutePinnedAsync(third, thirdPayout, "test-wallet", "Testing",
            "test-wallet-connection", 50m, 100m, 25m);
        Assert.Equal("NoOrder", missing.Recovery!.Outcome); Assert.Equal(2, live.Calls);
        Assert.Equal(20m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        Assert.Equal(0m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).HeldBalance);
        Assert.Equal(initialDestinationBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id)).AvailableBalance);
        Assert.Equal(33m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId)).HeldBalance);
        Assert.Equal(20m, (await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == bid.Id)).RemainingQuantity);
        Assert.Equal(TradeOrderStatus.Filled, (await db.TradeOrders.AsNoTracking().SingleAsync(x => x.Id == firstBid.Id)).Status);
        var ids = new[] { first, second, third };
        Assert.Equal(3, await db.Transfers.CountAsync(x => ids.Contains(x.Id) && x.Status == TransferStatus.PaymentReceived && x.DestinationAmount == 14500m));
        Assert.Single(await db.PayoutAttempts.AsNoTracking().Where(x => x.PayoutId == secondPayout).ToListAsync());
        // Prepare a dedicated, replay-safe hold over the entire verified house proceeds.
        // An invalid payout or an early posting attempt must not touch the ledger.
        await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendTreasuryAccountingService.PrepareAsync(db, reservations, first, thirdPayout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendTreasuryAccountingService.PrepareAsync(db, reservations, second, secondPayout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendTreasuryAccountingService.PostPrincipalAsync(db, reservations, first, firstPayout));
        var beforePrepare = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id);
        var prepared = await HouseSendTreasuryAccountingService.PrepareAsync(db, reservations, first, firstPayout);
        Assert.Equal("ProceedsAlreadyReserved", prepared.Outcome); Assert.Equal(14800m, prepared.DestinationReserved);
        Assert.Equal(14800m, prepared.DestinationResidualHeld); Assert.False(prepared.PayoutAuthorized);
        var repeatedPrepare = await HouseSendTreasuryAccountingService.PrepareAsync(db, reservations, first, firstPayout);
        Assert.Equal("ProceedsAlreadyReserved", repeatedPrepare.Outcome); Assert.Equal(prepared.ReservationId, repeatedPrepare.ReservationId);
        var heldDestination = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id);
        Assert.Equal(beforePrepare.AvailableBalance, heldDestination.AvailableBalance);
        Assert.Equal(beforePrepare.HeldBalance, heldDestination.HeldBalance);
        Assert.Equal(beforePrepare.SettledBalance, heldDestination.SettledBalance);
        await CheckNormalDispatchAsync(first, firstPayout, false); // ordinary dispatch must remain fenced
        // The new routed claim requires the exact pin, full settlement, and the
        // atomic proceeds hold; it cannot authorize a different payout or excess fee.
        async Task CheckRoutedClaimAsync(Guid payoutId, string wallet, string connection, decimal fee, bool allowed)
        {
            db.ChangeTracker.Clear();
            await using var claim = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            await HouseSendDispatchFence.LockTransferAsync(db, first, default);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payouts\" WHERE \"Id\" = {payoutId} FOR UPDATE");
            if (allowed)
                await HouseSendDispatchFence.EnsureRoutedDispatchAllowedAsync(db, reservations, first, payoutId,
                    wallet, "Testing", connection, fee, default);
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendDispatchFence.EnsureRoutedDispatchAllowedAsync(
                    db, reservations, first, payoutId, wallet, "Testing", connection, fee, default));
            await claim.RollbackAsync();
            db.ChangeTracker.Clear();
        }
        await CheckRoutedClaimAsync(firstPayout, "wrong-wallet", "test-wallet-connection", 25m, false);
        await CheckRoutedClaimAsync(firstPayout, "test-wallet", "wrong-connection", 25m, false);
        await CheckRoutedClaimAsync(thirdPayout, "test-wallet", "test-wallet-connection", 25m, false);
        await CheckRoutedClaimAsync(firstPayout, "test-wallet", "test-wallet-connection", 301m, false);
        await CheckRoutedClaimAsync(firstPayout, "test-wallet", "test-wallet-connection", 25m, true);
        Assert.False(await db.PayoutAttempts.AnyAsync(x => x.PayoutId == firstPayout));
        // Simulate a recorded failure before any principal allocation. The recovery
        // service must leave both the original customer hold and house proceeds intact.
        var simulatedFailure = await db.Payouts.SingleAsync(x => x.Id == firstPayout);
        simulatedFailure.Status = PayoutStatus.Failed; simulatedFailure.FailedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var failureRecovery = await HouseSendTreasuryAccountingService.RecoverAsync(db, reservations, first, firstPayout);
        Assert.Equal("FailedPayoutExposureHeldForReview", failureRecovery.Outcome);
        Assert.Equal(0m, failureRecovery.SourcePrincipalCompensated);
        Assert.Equal(heldDestination.HeldBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id)).HeldBalance);
        Assert.Equal(33m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId)).HeldBalance);
        // Restore only fixture state before exercising the separate successful scenario.
        simulatedFailure = await db.Payouts.SingleAsync(x => x.Id == firstPayout);
        simulatedFailure.Status = PayoutStatus.Pending; simulatedFailure.FailedAt = null;
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        // Simulate a recorded successful payout, and use the real normal consumer
        // capture implementation. The read model must identify the missing treasury
        // accounting, not present the gross difference as booked profit.
        var paidTransfer = await db.Transfers.SingleAsync(x => x.Id == first);
        var paidPayout = await db.Payouts.SingleAsync(x => x.Id == firstPayout);
        paidTransfer.Status = TransferStatus.Completed; paidTransfer.CompletedAt = DateTime.UtcNow;
        paidPayout.Status = PayoutStatus.Successful; paidPayout.CompletedAt = DateTime.UtcNow;
        paidPayout.ProviderPayoutId = TestReference("PAIDPIN");
        var funding = scope.ServiceProvider.GetRequiredService<KorridorX.Services.Wallets.IConsumerTransferFundingService>();
        Assert.True(funding.CaptureTransferReservation(paidTransfer, sender.UserId, "HouseAccountingFixture"));
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var inventory = await HouseSendReconciliationReadService.ListAsync(db, 1, 50);
        var inventoryItem = Assert.Single(inventory.Items, x => x.TransferId == first);
        Assert.False(inventoryItem.RequiresLinkReview);
        Assert.Equal(HouseSendOrderStagingService.OrderIdForTransfer(first), inventoryItem.OrderId);
        var firstPage = await HouseSendReconciliationReadService.ListAsync(db, 1, 1);
        Assert.Single(firstPage.Items);
        Assert.Equal(inventory.Meta.TotalItems, firstPage.Meta.TotalItems);
        Assert.True(firstPage.Meta.HasNextPage);
        var secondPage = await HouseSendReconciliationReadService.ListAsync(db, 2, 1);
        Assert.NotEqual(firstPage.Items[0].OrderId, Assert.Single(secondPage.Items).OrderId);
        Assert.Null(await HouseSendReconciliationReadService.ReadAsync(db, Guid.NewGuid()));
        var preAccountingReport = await HouseSendReconciliationReadService.ReadAsync(db, first);
        Assert.NotNull(preAccountingReport);
        Assert.Equal("TreasuryAccountingRequired", preAccountingReport.ReviewState);
        Assert.True(preAccountingReport.ProceedsReserveLedgerVerified);
        Assert.Equal(14800m, preAccountingReport.RecordedResidualHeld);
        Assert.False(preAccountingReport.SourceReplenishmentLedgerVerified);
        Assert.False(preAccountingReport.PayoutAuthorized);
        Assert.False(preAccountingReport.RealizedProfitVerified);
        var paidExposure = await HouseSendAccountingExposureService.ReadAsync(db, first);
        Assert.Equal("TreasuryAccountingRequired", paidExposure!.AccountingState);
        Assert.True(paidExposure.CustomerCaptureLedgerVerified);
        Assert.Equal(11m, paidExposure.CustomerCapturedAmount);
        Assert.False(paidExposure.AccountingPosted); Assert.False(paidExposure.RealizedProfitVerified);
        Assert.Equal(20m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        Assert.Equal(initialDestinationBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id)).AvailableBalance);
        Assert.Equal(22m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId)).HeldBalance);
        var sourceBeforePosting = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id);
        var damaged = await db.LedgerTransactions.SingleAsync(x => x.Id == atomicReserves[0].Id);
        damaged.ReversedAt = DateTime.UtcNow; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendTreasuryAccountingService.PostPrincipalAsync(db, reservations, first, firstPayout));
        Assert.Equal(sourceBeforePosting.AvailableBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        damaged = await db.LedgerTransactions.SingleAsync(x => x.Id == atomicReserves[0].Id);
        damaged.ReversedAt = null; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        // Exercise the actual payout-status lifecycle in its caller-owned
        // transaction. A replay of the authoritative success must post the
        // principal, but cannot commit the caller's transaction.
        var lifecycle = scope.ServiceProvider.GetRequiredService<KorridorX.Services.Payments.IPayoutStatusService>();
        var successfulProviderId = (await db.Payouts.AsNoTracking().SingleAsync(x => x.Id == firstPayout)).ProviderPayoutId!;
        var lifecycleAttempt = new KorridorX.Models.Payments.PayoutAttempt
        {
            PayoutId = firstPayout, Status = ProviderRequestStatus.Successful, ProviderResponseId = successfulProviderId
        };
        db.PayoutAttempts.Add(lifecycleAttempt); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var terminalContext = new KorridorX.Services.Payments.PayoutStatusTransitionContext(
            Source: "HouseAccountingFixture", ProviderPayoutId: successfulProviderId,
            ProviderResponseId: successfulProviderId, IsAuthoritativeProviderOutcome: true);
        await using (var outer = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
        {
            var livePayout = await db.Payouts.Include(x => x.Transfer).Include(x => x.Attempts).SingleAsync(x => x.Id == firstPayout);
            var liveAttempt = livePayout.Attempts.Single(x => x.Id == lifecycleAttempt.Id);
            Assert.False(await lifecycle.ApplyTransitionAsync(livePayout, PayoutStatus.Successful, terminalContext, liveAttempt));
            Assert.Same(outer, db.Database.CurrentTransaction);
            Assert.Equal(EntityState.Unchanged, db.Entry(livePayout).State);
            Assert.Single(await db.LedgerTransactions.AsNoTracking().Where(x =>
                x.IdempotencyScope == "HouseSendPrincipalReplenishment:v1" && x.RelatedEntityId == firstPayout).ToListAsync());
            await outer.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.False(await db.LedgerTransactions.AsNoTracking().AnyAsync(x =>
            x.IdempotencyScope == "HouseSendPrincipalReplenishment:v1" && x.RelatedEntityId == firstPayout));
        Assert.Equal(sourceBeforePosting.AvailableBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        // Retain the original standalone recovery assertions after rollback.
        var recoveryPost = await HouseSendTreasuryAccountingService.RecoverAsync(db, reservations, first, firstPayout);
        Assert.Equal("PrincipalPostedResidualHeld", recoveryPost.Outcome);
        Assert.False(recoveryPost.PayoutAuthorized); Assert.False(recoveryPost.RealizedProfitVerified);
        var posted = recoveryPost.Principal!;
        Assert.Equal("PrincipalPostedResidualHeld", posted.Outcome);
        Assert.Equal(10m, posted.SourcePrincipalReplenished); Assert.Equal(14500m, posted.DestinationPrincipalCaptured);
        Assert.Equal(300m, posted.DestinationResidualHeld); Assert.False(posted.RealizedProfitVerified); Assert.False(posted.PayoutAuthorized);
        // A corrupted reserve must not erase an already authoritative payout
        // outcome. The accounting savepoint rolls back independently and marks
        // the transfer for review. Roll back the fixture corruption and review.
        await using (var outer = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
        {
            var badReserve = await db.LedgerTransactions.SingleAsync(x => x.Id == atomicReserves[0].Id);
            badReserve.ReversedAt = DateTime.UtcNow; await db.SaveChangesAsync();
            var livePayout = await db.Payouts.Include(x => x.Transfer).Include(x => x.Attempts).SingleAsync(x => x.Id == firstPayout);
            Assert.False(await lifecycle.ApplyTransitionAsync(livePayout, PayoutStatus.Successful, terminalContext,
                livePayout.Attempts.Single(x => x.Id == lifecycleAttempt.Id)));
            Assert.Equal(PayoutStatus.Successful, livePayout.Status);
            Assert.True(livePayout.Transfer!.IsOperationalHold);
            Assert.True(await db.AuditLogs.AsNoTracking().AnyAsync(x => x.Action == "HOUSE_SEND_ACCOUNTING_REVIEW" &&
                x.EntityId == firstPayout.ToString("D")));
            await outer.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        var postedAgain = await HouseSendTreasuryAccountingService.PostPrincipalAsync(db, reservations, first, firstPayout);
        Assert.Equal("PrincipalAlreadyPostedResidualHeld", postedAgain.Outcome); Assert.Equal(posted.ReservationId, postedAgain.ReservationId);
        var sourceAfterPosting = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id);
        var destinationAfterPosting = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id);
        Assert.Equal(sourceBeforePosting.AvailableBalance + 10m, sourceAfterPosting.AvailableBalance);
        Assert.Equal(sourceBeforePosting.SettledBalance + 10m, sourceAfterPosting.SettledBalance);
        Assert.Equal(sourceBeforePosting.HeldBalance, sourceAfterPosting.HeldBalance);
        Assert.Equal(beforePrepare.AvailableBalance, destinationAfterPosting.AvailableBalance);
        Assert.Equal(beforePrepare.SettledBalance - 14500m, destinationAfterPosting.SettledBalance);
        Assert.Equal(beforePrepare.HeldBalance - 14500m, destinationAfterPosting.HeldBalance);
        var accountingLedgers = await db.LedgerTransactions.AsNoTracking().Include(x => x.Postings)
            .Where(x => x.RelatedEntityType == "HouseSendPayoutAccounting" && x.RelatedEntityId == firstPayout).ToListAsync();
        Assert.Equal(4, accountingLedgers.Count);
        var replenishment = Assert.Single(accountingLedgers, x => x.Type == LedgerTransactionType.Treasury);
        Assert.Equal(10m, replenishment.Amount);
        Assert.Contains(replenishment.Postings, x => x.FinancialAccountId == sender.BaseAccountId && x.Side == LedgerPostingSide.Debit && x.BalanceBucket == LedgerBalanceBucket.Settlement && x.Amount == 10m);
        Assert.Contains(replenishment.Postings, x => x.FinancialAccountId == source.Id && x.Side == LedgerPostingSide.Credit && x.BalanceBucket == LedgerBalanceBucket.Available && x.Amount == 10m);
        Assert.Equal(11m, (await db.FinancialReservations.AsNoTracking().SingleAsync(x => x.RelatedEntityType == "Transfer" && x.RelatedEntityId == first)).CapturedAmount);
        var postedReport = await HouseSendReconciliationReadService.ReadAsync(db, first);
        Assert.Equal("PrincipalLedgerPostedProviderCostsReview", postedReport!.ReviewState);
        Assert.True(postedReport.SourceReplenishmentLedgerVerified);
        Assert.True(postedReport.DestinationCaptureLedgerVerified);
        Assert.Equal(14500m, postedReport.RecordedDestinationCaptured);
        Assert.Equal(300m, postedReport.RecordedResidualHeld);
        Assert.False(postedReport.RealizedProfitVerified);
        // A reversed accounting leg must not be interpreted as permission to post again.
        var changedLedger = await db.LedgerTransactions.SingleAsync(x => x.Id == replenishment.Id);
        changedLedger.ReversedAt = DateTime.UtcNow; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var damagedReport = await HouseSendReconciliationReadService.ReadAsync(db, first);
        Assert.Equal("RequiresReconciliation", damagedReport!.ReviewState);
        Assert.False(damagedReport.SourceReplenishmentLedgerVerified);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendTreasuryAccountingService.PostPrincipalAsync(db, reservations, first, firstPayout));
        Assert.Equal(sourceAfterPosting.AvailableBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        changedLedger = await db.LedgerTransactions.SingleAsync(x => x.Id == replenishment.Id);
        changedLedger.ReversedAt = null; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        // A recorded provider reversal plus the real consumer-wallet refund
        // must not leave both the refund and house replenishment drawing from
        // the same captured source principal. No destination return is assumed.
        paidTransfer = await db.Transfers.SingleAsync(x => x.Id == first);
        paidPayout = await db.Payouts.SingleAsync(x => x.Id == firstPayout);
        paidPayout.Status = PayoutStatus.Reversed; paidPayout.ReversedAt = DateTime.UtcNow;
        paidTransfer.Status = TransferStatus.Refunded;
        Assert.True(funding.ReleaseTransferReservation(paidTransfer, "Fixture provider reversal", sender.UserId, "HouseAccountingFixture"));
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var refundWallet = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId);
        var refundLedger = await db.LedgerTransactions.SingleAsync(x => x.Type == LedgerTransactionType.ReservationRelease &&
            x.RelatedEntityType == "Transfer" && x.RelatedEntityId == first);
        refundLedger.ReversedAt = DateTime.UtcNow; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendTreasuryAccountingService.RecoverAsync(db, reservations, first, firstPayout));
        Assert.Equal(sourceAfterPosting.AvailableBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        refundLedger = await db.LedgerTransactions.SingleAsync(x => x.Id == refundLedger.Id);
        refundLedger.ReversedAt = null; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        // Another treasury reservation can make the replenished principal unavailable.
        // Do not overdraw or attempt compensation until liquidity is restored.
        var competingHold = await reservations.ReserveAsync(source.Id, FinancialReservationType.Other,
            "HouseRefundRecoveryFixture", Guid.NewGuid(), sourceAfterPosting.AvailableBalance, null);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var insufficient = await HouseSendTreasuryAccountingService.RecoverAsync(db, reservations, first, firstPayout);
        Assert.Equal("InsufficientHouseSourceForCompensationReview", insufficient.Outcome);
        Assert.Equal(0m, insufficient.SourcePrincipalCompensated);
        Assert.Equal(0m, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id)).AvailableBalance);
        await reservations.ReleaseAsync(competingHold.Id, competingHold.Amount, "Fixture release", null);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        // Verify the reversal hook also joins the payout lifecycle transaction
        // and does not assume provider destination cash was returned.
        await using (var outer = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
        {
            var livePayout = await db.Payouts.Include(x => x.Transfer).Include(x => x.Attempts).SingleAsync(x => x.Id == firstPayout);
            Assert.False(await lifecycle.ApplyTransitionAsync(livePayout, PayoutStatus.Reversed, terminalContext,
                livePayout.Attempts.Single(x => x.Id == lifecycleAttempt.Id)));
            Assert.Equal(PayoutStatus.Reversed, livePayout.Status);
            Assert.True(livePayout.Transfer!.IsOperationalHold);
            Assert.Single(await db.LedgerTransactions.AsNoTracking().Where(x =>
                x.IdempotencyScope == "HouseSendSourceRefundCompensation:v1" && x.RelatedEntityId == firstPayout).ToListAsync());
            await outer.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.False(await db.LedgerTransactions.AsNoTracking().AnyAsync(x =>
            x.IdempotencyScope == "HouseSendSourceRefundCompensation:v1" && x.RelatedEntityId == firstPayout));
        var compensation = await HouseSendTreasuryAccountingService.RecoverAsync(db, reservations, first, firstPayout);
        Assert.Equal("SourceCompensatedDestinationReview", compensation.Outcome);
        Assert.Equal(10m, compensation.SourcePrincipalCompensated);
        Assert.False(compensation.PayoutAuthorized); Assert.False(compensation.RealizedProfitVerified);
        var compensationReplay = await HouseSendTreasuryAccountingService.RecoverAsync(db, reservations, first, firstPayout);
        Assert.Equal("SourceAlreadyCompensatedDestinationReview", compensationReplay.Outcome);
        var refundedReport = await HouseSendReconciliationReadService.ReadAsync(db, first);
        Assert.Equal("SourceCompensationLedgerPostedDestinationReview", refundedReport!.ReviewState);
        Assert.True(refundedReport.SourceCompensationLedgerVerified);
        Assert.Equal(300m, refundedReport.RecordedResidualHeld);
        Assert.False(refundedReport.RealizedProfitVerified);
        var compensatedSource = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == source.Id);
        Assert.Equal(sourceAfterPosting.AvailableBalance - 10m, compensatedSource.AvailableBalance);
        Assert.Equal(sourceAfterPosting.SettledBalance - 10m, compensatedSource.SettledBalance);
        var retainedDestination = await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == destination.Id);
        Assert.Equal(destinationAfterPosting.AvailableBalance, retainedDestination.AvailableBalance);
        Assert.Equal(destinationAfterPosting.HeldBalance, retainedDestination.HeldBalance);
        Assert.Equal(destinationAfterPosting.SettledBalance, retainedDestination.SettledBalance);
        Assert.Equal(refundWallet.AvailableBalance, (await db.FinancialAccounts.AsNoTracking().SingleAsync(x => x.Id == sender.BaseAccountId)).AvailableBalance);
        var compensationLedger = await db.LedgerTransactions.AsNoTracking().Include(x => x.Postings)
            .SingleAsync(x => x.IdempotencyScope == "HouseSendSourceRefundCompensation:v1" && x.RelatedEntityId == firstPayout);
        Assert.Equal(10m, compensationLedger.Amount);
        Assert.Contains(compensationLedger.Postings, x => x.FinancialAccountId == source.Id && x.Side == LedgerPostingSide.Debit && x.BalanceBucket == LedgerBalanceBucket.Available && x.Amount == 10m);
        Assert.Contains(compensationLedger.Postings, x => x.FinancialAccountId == sender.BaseAccountId && x.Side == LedgerPostingSide.Credit && x.BalanceBucket == LedgerBalanceBucket.Settlement && x.Amount == 10m);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HouseSendTreasuryAccountingService.PostPrincipalAsync(db, reservations, first, firstPayout));
    }

    private sealed class CallbackMatcher(Func<Guid, CancellationToken, Task<int>> callback) : IMarketplaceMatchingEngine
    {
        public Task<int> MatchOrderAsync(Guid orderId, CancellationToken ct = default) => callback(orderId, ct);
    }

    private async Task<MarketplacePairDto> CreatePairAsync(
        IMarketplaceOperationsService operations,
        string baseAssetCode,
        string quoteAssetCode)
    {
        return await operations.CreatePairAsync(
            new CreateMarketplacePairRequestDto(
                baseAssetCode,
                quoteAssetCode,
                MinimumOrderQuantity: 1m,
                MaximumOrderQuantity: 1000000m,
                QuantityIncrement: 1m,
                PriceIncrement: 0.01m,
                Status: MarketplacePairStatus.Active),
            actionedByUserId: null);
    }

    private async Task<TraderFixture> CreateApprovedTraderAsync(
        AppDbContext db,
        string label,
        string baseAssetCode,
        string quoteAssetCode,
        decimal baseBalance,
        decimal quoteBalance)
    {
        using var client = _fixture.CreateClient();

        var email = $"{label}-{Guid.NewGuid():N}@example.test";

        var (registration, _) = await client.RegisterConfirmAndLoginAsync(
            _fixture.Factory.Services,
            new RegisterRequestDto(
                "Market",
                "Tester",
                email,
                "ReleaseCandidate!123",
                "+12145550101",
                "CA",
                UserType.Consumer));

        db.ChangeTracker.Clear();

        var profile = await db.CustomerProfiles
            .SingleAsync(x => x.UserId == registration.UserId);

        profile.KycStatus = KycStatus.Approved;
        profile.KycApprovedAt = DateTime.UtcNow;

        var baseAccount = new FinancialAccount
        {
            OwnerType = FinancialAccountOwnerType.User,
            OwnerId = registration.UserId,
            AccountCode = TestReference($"ACC-{baseAssetCode}"),
            AssetCode = baseAssetCode,
            AccountType = FinancialAccountType.Customer,
            Status = FinancialAccountStatus.Active,
            SettledBalance = baseBalance,
            AvailableBalance = baseBalance,
            HeldBalance = 0m
        };

        var quoteAccount = new FinancialAccount
        {
            OwnerType = FinancialAccountOwnerType.User,
            OwnerId = registration.UserId,
            AccountCode = TestReference($"ACC-{quoteAssetCode}"),
            AssetCode = quoteAssetCode,
            AccountType = FinancialAccountType.Customer,
            Status = FinancialAccountStatus.Active,
            SettledBalance = quoteBalance,
            AvailableBalance = quoteBalance,
            HeldBalance = 0m
        };

        db.FinancialAccounts.AddRange(baseAccount, quoteAccount);
        await db.SaveChangesAsync();

        return new TraderFixture(
            registration.UserId,
            baseAccount.Id,
            quoteAccount.Id);
    }

    private static CreateTradeOrderRequestDto LimitOrder(
        Guid pairId,
        TradeOrderSide side,
        decimal quantity,
        decimal price) =>
        new(
            pairId,
            side,
            TradeOrderType.Limit,
            quantity,
            price,
            TradeOrderTimeInForce.GoodTillCancelled);

    private static TradeOrder NewStoredOrder(
        MarketplacePairDto pair,
        TraderFixture trader,
        TradeOrderSide side,
        decimal quantity,
        decimal price) =>
        new()
        {
            Reference = TestReference("ORD"),
            MarketplacePairId = pair.Id,
            OwnerType = FinancialAccountOwnerType.User,
            OwnerId = trader.UserId,
            BaseFinancialAccountId = trader.BaseAccountId,
            QuoteFinancialAccountId = trader.QuoteAccountId,
            Side = side,
            OrderType = TradeOrderType.Limit,
            TimeInForce = TradeOrderTimeInForce.GoodTillCancelled,
            Status = TradeOrderStatus.Filled,
            OriginalQuantity = quantity,
            RemainingQuantity = 0m,
            FilledQuantity = quantity,
            LimitPrice = price,
            AverageFillPrice = price,
            OpenedAt = DateTime.UtcNow,
            FilledAt = DateTime.UtcNow
        };

    private static string TestReference(string prefix)
    {
        var value = $"{prefix}-{Guid.NewGuid():N}";
        return value.Length <= 60 ? value : value[..60];
    }

    private sealed record TraderFixture(
        Guid UserId,
        Guid BaseAccountId,
        Guid QuoteAccountId);
}
