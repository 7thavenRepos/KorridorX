using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using KorridorX.Data;
using KorridorX.Dtos.Marketplace;
using KorridorX.Infrastructure;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Marketplace;
using KorridorX.Services.FinancialCore;
using KorridorX.Services.Pagination;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Marketplace;

public class MarketplaceOrderService : IMarketplaceOrderService
{
    private readonly AppDbContext _db;
    private readonly IFinancialReservationService _reservationService;
    private readonly IMarketplaceMatchingEngine _matchingEngine;
    private readonly ILogger<MarketplaceOrderService> _logger;

    public MarketplaceOrderService(
        AppDbContext db,
        IFinancialReservationService reservationService,
        IMarketplaceMatchingEngine matchingEngine,
        ILogger<MarketplaceOrderService> logger)
    {
        _db = db;
        _reservationService = reservationService;
        _matchingEngine = matchingEngine;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MarketplacePairDto>> GetActivePairsAsync(CancellationToken ct = default)
    {
        return await _db.MarketplacePairs
            .AsNoTracking()
            .Where(x => !x.IsDeleted && x.Status == MarketplacePairStatus.Active &&
                x.BaseAsset.IsSupported && x.QuoteAsset.IsSupported &&
                x.BaseAsset.IndividualEnabled && x.QuoteAsset.IndividualEnabled &&
                x.BaseAsset.TradingEnabled && x.QuoteAsset.TradingEnabled)
            .OrderBy(x => x.Code)
            .Select(x => new MarketplacePairDto(
                x.Id,
                x.Code,
                x.BaseAssetCode,
                x.QuoteAssetCode,
                x.Status,
                x.MinimumOrderQuantity,
                x.MaximumOrderQuantity,
                x.QuantityIncrement,
                x.PriceIncrement))
            .ToListAsync(ct);
    }

    public async Task<OrderBookDto> GetOrderBookAsync(
        Guid marketplacePairId,
        int depth = 20,
        CancellationToken ct = default)
    {
        depth = Math.Clamp(depth, 1, 100);

        var pair = await _db.MarketplacePairs
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == marketplacePairId && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Marketplace pair not found.");

        var now = DateTime.UtcNow;

        // Aggregate, sort, and bound the price levels in PostgreSQL. The shared
        // query is also used by the business order book, so both endpoints
        // apply identical open-order, expiry, and soft-delete filters.
        // Materialize the bounded result before constructing DTO records:
        // projecting OrderBookLevelDto inside the grouped IQueryable prevents
        // EF Core/Npgsql from translating the consumer order-book query.
        var bidLevels = await BusinessOrderBookPageQueries
            .Levels(_db, marketplacePairId, TradeOrderSide.Buy, now)
            .Take(depth)
            .ToListAsync(ct);

        var askLevels = await BusinessOrderBookPageQueries
            .Levels(_db, marketplacePairId, TradeOrderSide.Sell, now)
            .Take(depth)
            .ToListAsync(ct);

        var bids = bidLevels
            .Select(x => new OrderBookLevelDto(x.Price, x.Quantity, x.OrderCount))
            .ToList();
        var asks = askLevels
            .Select(x => new OrderBookLevelDto(x.Price, x.Quantity, x.OrderCount))
            .ToList();

        return new OrderBookDto(pair.Id, pair.Code, bids, asks, now);
    }

    public async Task<TradeOrderDto> CreateOrderAsync(
        Guid userId,
        CreateTradeOrderRequestDto request,
        CancellationToken ct = default)
    {
        if (request.OrderType != TradeOrderType.Limit)
        {
            throw new InvalidOperationException("Only limit orders are enabled in the initial marketplace release.");
        }

        if (request.TimeInForce is not TradeOrderTimeInForce.GoodTillCancelled and not TradeOrderTimeInForce.ImmediateOrCancel)
        {
            throw new InvalidOperationException("Only good-till-cancelled and immediate-or-cancel orders are enabled in the initial marketplace release.");
        }

        if (request.Side is not TradeOrderSide.Buy and not TradeOrderSide.Sell)
            throw new InvalidOperationException("Invalid marketplace order side.");

        // A keyed immediate request is a single durable financial intent. Its
        // order primary key is scoped to the authenticated consumer, so the
        // database itself prevents two reservations for the same request.
        Guid? keyedOrderId = null;
        if (request.ClientRequestId.HasValue)
        {
            if (request.ClientRequestId.Value == Guid.Empty ||
                request.TimeInForce != TradeOrderTimeInForce.ImmediateOrCancel ||
                request.ExpiresAt.HasValue)
                throw new InvalidOperationException("A client request ID is supported only for immediate orders with a server-managed expiry.");

            keyedOrderId = InstantOrderId(userId, request.ClientRequestId.Value);
            var prior = await FindKeyedOrderAsync(keyedOrderId.Value, userId, request, ct);
            if (prior is not null)
                return prior; // Read only: never run matching again on replay.
        }

        var profile = await _db.CustomerProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Customer profile not found.");

        if (profile.KycStatus != KycStatus.Approved)
        {
            throw new InvalidOperationException("Approved KYC is required before marketplace trading.");
        }

        var pair = await _db.MarketplacePairs
            .Include(x => x.BaseAsset)
            .Include(x => x.QuoteAsset)
            .FirstOrDefaultAsync(x => x.Id == request.MarketplacePairId && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Marketplace pair not found.");

        if (!pair.BaseAsset.IsSupported || !pair.QuoteAsset.IsSupported ||
            !pair.BaseAsset.IndividualEnabled || !pair.QuoteAsset.IndividualEnabled)
            throw new InvalidOperationException("One or more assets in this pair are unavailable for Individual trading.");

        ValidatePairAndOrder(pair, request);

        var accounts = await _db.FinancialAccounts
            .Where(x =>
                x.OwnerType == FinancialAccountOwnerType.User &&
                x.OwnerId == userId &&
                (x.AssetCode == pair.BaseAssetCode || x.AssetCode == pair.QuoteAssetCode) &&
                !x.IsDeleted)
            .ToListAsync(ct);

        var baseAccount = accounts.FirstOrDefault(x => x.AssetCode == pair.BaseAssetCode)
            ?? throw new InvalidOperationException($"A {pair.BaseAssetCode} financial account is required to trade this pair.");
        var quoteAccount = accounts.FirstOrDefault(x => x.AssetCode == pair.QuoteAssetCode)
            ?? throw new InvalidOperationException($"A {pair.QuoteAssetCode} financial account is required to trade this pair.");

        EnsureTradeAccount(baseAccount, userId, pair.BaseAssetCode);
        EnsureTradeAccount(quoteAccount, userId, pair.QuoteAssetCode);

        var order = new TradeOrder
        {
            Id = keyedOrderId ?? Guid.NewGuid(),
            Reference = GenerateReference("KXORD"),
            MarketplacePairId = pair.Id,
            MarketplacePair = pair,
            OwnerType = FinancialAccountOwnerType.User,
            OwnerId = userId,
            BaseFinancialAccountId = baseAccount.Id,
            BaseFinancialAccount = baseAccount,
            QuoteFinancialAccountId = quoteAccount.Id,
            QuoteFinancialAccount = quoteAccount,
            Side = request.Side,
            OrderType = request.OrderType,
            TimeInForce = request.TimeInForce,
            Status = TradeOrderStatus.PendingReservation,
            OriginalQuantity = request.Quantity,
            RemainingQuantity = request.Quantity,
            FilledQuantity = 0m,
            LimitPrice = request.LimitPrice,
            ExpiresAt = null,
            CreatedByUserId = userId
        };

        try
        {
            await using (var tx = await _db.Database.BeginTransactionAsync(ct))
            {
                _db.TradeOrders.Add(order);
                await _db.SaveChangesAsync(ct);

                var reservationAccount = request.Side == TradeOrderSide.Sell ? baseAccount : quoteAccount;
                var reservationAmount = request.Side == TradeOrderSide.Sell
                    ? request.Quantity
                    : request.Quantity * request.LimitPrice!.Value;

                var reservation = await _reservationService.ReserveAsync(
                    reservationAccount.Id,
                    FinancialReservationType.MarketplaceTrade,
                    nameof(TradeOrder),
                    order.Id,
                    reservationAmount,
                    userId,
                    nameof(MarketplacePair),
                    pair.Id,
                    ct);

                order.ReservationId = reservation.Id;
                order.Reservation = reservation;
                order.Status = TradeOrderStatus.Open;
                order.OpenedAt = DateTime.UtcNow;
                if (order.TimeInForce == TradeOrderTimeInForce.ImmediateOrCancel)
                    order.ExpiresAt = order.OpenedAt.Value.AddMinutes(1);
                order.LastUpdatedAt = DateTime.UtcNow;
                order.LastUpdatedByUserId = userId;

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
        catch (DbUpdateException ex) when (keyedOrderId.HasValue &&
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The losing transaction has been disposed. Only return an order
            // if the winning committed row is this exact consumer's intent.
            _db.ChangeTracker.Clear();
            var prior = await FindKeyedOrderAsync(keyedOrderId.Value, userId, request, ct);
            if (prior is not null)
                return prior;
            throw;
        }

        await MatchAndCloseAsync(order, token => CancelOrderAsync(userId, order.Id, token), ct);

        return await GetOrderAsync(userId, order.Id, ct);
    }

    public async Task<TradeOrderDto> CancelOrderAsync(
        Guid userId,
        Guid orderId,
        CancellationToken ct = default)
    {
        _db.ChangeTracker.Clear();
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var order = await _db.TradeOrders
            .Include(x => x.MarketplacePair)
            .FirstOrDefaultAsync(x =>
                x.Id == orderId &&
                x.OwnerType == FinancialAccountOwnerType.User &&
                x.OwnerId == userId &&
                !x.IsDeleted,
                ct)
            ?? throw new InvalidOperationException("Trade order not found.");

        if (order.Status == TradeOrderStatus.Cancelled)
        {
            return ToDto(order);
        }

        if (order.Status is TradeOrderStatus.Filled or TradeOrderStatus.Expired or TradeOrderStatus.Rejected)
        {
            throw new InvalidOperationException($"Order cannot be cancelled while its status is '{order.Status}'.");
        }

        if (order.ReservationId.HasValue)
        {
            var releaseAmount = await CalculateCancellationReleaseAmountAsync(order, ct);
            if (releaseAmount > 0m)
            {
                await _reservationService.ReleaseAsync(
                    order.ReservationId.Value,
                    releaseAmount,
                    $"Marketplace order {order.Reference} cancelled.",
                    userId,
                    ct);
            }
        }

        order.Status = TradeOrderStatus.Cancelled;
        order.CancelledAt = DateTime.UtcNow;
        order.CancellationReason = "Cancelled by user.";
        order.LastUpdatedAt = DateTime.UtcNow;
        order.LastUpdatedByUserId = userId;

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return ToDto(order);
    }

    public async Task<TradeOrderDto> GetOrderAsync(Guid userId, Guid orderId, CancellationToken ct = default)
    {
        var order = await _db.TradeOrders
            .AsNoTracking()
            .Include(x => x.MarketplacePair)
            .FirstOrDefaultAsync(x =>
                x.Id == orderId &&
                x.OwnerType == FinancialAccountOwnerType.User &&
                x.OwnerId == userId &&
                !x.IsDeleted,
                ct)
            ?? throw new InvalidOperationException("Trade order not found.");

        return ToDto(order);
    }

    public async Task<ConsumerOrderDetailDto?> GetConsumerOrderDetailAsync(
        Guid userId, Guid orderId, int page = 1, int pageSize = 20,
        CancellationToken ct = default)
    {
        if (page < 1 || page > 1000000 || pageSize < 1 || pageSize > 50)
            throw new InvalidOperationException("Invalid order detail pagination.");

        // A consistent snapshot across status, aggregate settlement and the fill page.
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var order = await _db.TradeOrders.AsNoTracking().Include(x => x.MarketplacePair)
            .SingleOrDefaultAsync(x => x.Id == orderId && !x.IsDeleted &&
                x.OwnerType == FinancialAccountOwnerType.User && x.OwnerId == userId, ct);
        if (order is null)
        {
            await tx.CommitAsync(ct);
            return null;
        }

        var matches = _db.TradeMatches.AsNoTracking().Where(x => !x.IsDeleted &&
            (x.BuyOrderId == orderId || x.SellOrderId == orderId));
        var settled = matches.Where(x => x.Status == TradeMatchStatus.Settled &&
            x.Trade != null && !x.Trade.IsDeleted && x.Trade.Status == TradeStatus.Completed &&
            x.Trade.BaseLedgerTransactionId.HasValue && x.Trade.QuoteLedgerTransactionId.HasValue);
        var settledBase = await settled.SumAsync(x => x.BaseQuantity, ct);
        var settledQuote = await settled.SumAsync(x => x.QuoteQuantity, ct);
        if (settledBase > order.FilledQuantity)
            throw new InvalidOperationException("Marketplace execution requires reconciliation.");
        var totalFills = await matches.CountAsync(ct);
        var rows = await matches.OrderBy(x => x.MatchedAt).ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new
            {
                x.Reference, x.Price, x.BaseQuantity, x.QuoteQuantity, x.MatchedAt,
                IsSettled = x.Status == TradeMatchStatus.Settled && x.Trade != null &&
                    !x.Trade.IsDeleted && x.Trade.Status == TradeStatus.Completed &&
                    x.Trade.BaseLedgerTransactionId.HasValue && x.Trade.QuoteLedgerTransactionId.HasValue,
                CompletedAt = x.Trade == null ? null : x.Trade.CompletedAt,
                TradeReference = x.Trade == null ? null : x.Trade.Reference
            }).ToListAsync(ct);
        var fills = rows.Select(x => new ConsumerOrderFillDto(x.Reference, x.Price,
            x.BaseQuantity, x.QuoteQuantity, x.IsSettled, x.MatchedAt,
            x.IsSettled ? x.CompletedAt : null, x.IsSettled ? x.TradeReference : null)).ToList();
        await tx.CommitAsync(ct);
        return new ConsumerOrderDetailDto(ToDto(order), order.MarketplacePair.BaseAssetCode,
            order.MarketplacePair.QuoteAssetCode, order.FilledAt, order.CancelledAt, order.RejectedAt,
            settledBase, settledQuote, order.FilledQuantity - settledBase, page, pageSize, totalFills, fills);
    }

    public async Task<InstantOrderExecutionDto?> GetInstantExecutionAsync(
        Guid userId, Guid clientRequestId, CancellationToken ct = default)
    {
        if (clientRequestId == Guid.Empty)
            throw new InvalidOperationException("A nonempty client request ID is required.");

        var orderId = InstantOrderId(userId, clientRequestId);
        // Keep order and ledger-settlement observations in one database snapshot.
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var order = await _db.TradeOrders.AsNoTracking().Include(x => x.MarketplacePair)
            .SingleOrDefaultAsync(x => x.Id == orderId && !x.IsDeleted &&
                x.OwnerType == FinancialAccountOwnerType.User && x.OwnerId == userId &&
                x.TimeInForce == TradeOrderTimeInForce.ImmediateOrCancel, ct);
        if (order is null)
        {
            await tx.CommitAsync(ct);
            return null;
        }

        var settled = await _db.TradeMatches.AsNoTracking()
            .Where(x => !x.IsDeleted && (x.BuyOrderId == orderId || x.SellOrderId == orderId) &&
                x.Status == TradeMatchStatus.Settled && x.Trade != null && !x.Trade.IsDeleted &&
                x.Trade.Status == TradeStatus.Completed && x.Trade.BaseLedgerTransactionId.HasValue &&
                x.Trade.QuoteLedgerTransactionId.HasValue)
            .Select(x => new { x.BaseQuantity, x.QuoteQuantity })
            .ToListAsync(ct);
        var settledBase = settled.Sum(x => x.BaseQuantity);
        var settledQuote = settled.Sum(x => x.QuoteQuantity);
        if (settledBase > order.FilledQuantity)
            throw new InvalidOperationException("Marketplace execution requires reconciliation.");
        await tx.CommitAsync(ct);
        return new InstantOrderExecutionDto(ToDto(order), settledBase, settledQuote,
            order.FilledQuantity - settledBase);
    }

    private static Guid InstantOrderId(Guid userId, Guid clientRequestId)
    {
        var key = Encoding.UTF8.GetBytes($"KorridorX:ConsumerMarketplace:IOC:v1:{userId:N}:{clientRequestId:N}");
        return new Guid(SHA256.HashData(key).AsSpan(0, 16));
    }

    private async Task<TradeOrderDto?> FindKeyedOrderAsync(
        Guid orderId, Guid userId, CreateTradeOrderRequestDto request, CancellationToken ct)
    {
        // Include soft-deleted rows: an old financial intent must not be recreated.
        var existing = await _db.TradeOrders.AsNoTracking().Include(x => x.MarketplacePair)
            .SingleOrDefaultAsync(x => x.Id == orderId, ct);
        if (existing is null)
            return null;
        if (existing.IsDeleted || existing.OwnerType != FinancialAccountOwnerType.User ||
            existing.OwnerId != userId || existing.MarketplacePairId != request.MarketplacePairId ||
            existing.Side != request.Side || existing.OrderType != request.OrderType ||
            existing.TimeInForce != request.TimeInForce || existing.OriginalQuantity != request.Quantity ||
            existing.LimitPrice != request.LimitPrice)
            throw new InvalidOperationException("This client request ID cannot be used for this order.");
        return ToDto(existing);
    }

    public async Task<PagedResult<TradeOrderDto>> GetMyOrdersAsync(
        Guid userId,
        int page = 1,
        int pageSize = 20,
        CancellationToken ct = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.TradeOrders
            .AsNoTracking()
            .Include(x => x.MarketplacePair)
            .Where(x =>
                x.OwnerType == FinancialAccountOwnerType.User &&
                x.OwnerId == userId &&
                !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt);

        var total = await query.CountAsync(ct);
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedResult<TradeOrderDto>
        {
            Items = items.Select(ToDto).ToList(),
            Meta = new PageMeta
            {
                Page = page,
                PageSize = pageSize,
                TotalItems = total
            }
        };
    }



    public async Task<TradeOrderDto> CreateOrderForOwnerAsync(
        FinancialAccountOwnerType ownerType,
        Guid ownerId,
        Guid? actionedByUserId,
        CreateTradeOrderRequestDto request,
        CancellationToken ct = default)
    {
        if (request.ClientRequestId.HasValue)
            throw new InvalidOperationException("Client request IDs are supported only for consumer immediate orders.");

        if (request.OrderType != TradeOrderType.Limit)
            throw new InvalidOperationException("Only limit orders are enabled in the initial marketplace release.");

        if (request.TimeInForce is not TradeOrderTimeInForce.GoodTillCancelled and not TradeOrderTimeInForce.ImmediateOrCancel)
            throw new InvalidOperationException("Only good-till-cancelled and immediate-or-cancel orders are enabled in the initial marketplace release.");

        var pair = await _db.MarketplacePairs
            .Include(x => x.BaseAsset)
            .Include(x => x.QuoteAsset)
            .FirstOrDefaultAsync(x => x.Id == request.MarketplacePairId && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Marketplace pair not found.");

        ValidatePairAndOrder(pair, request);

        var accounts = await _db.FinancialAccounts
            .Where(x =>
                x.OwnerType == ownerType &&
                x.OwnerId == ownerId &&
                x.AccountType == FinancialAccountType.Customer &&
                (x.AssetCode == pair.BaseAssetCode || x.AssetCode == pair.QuoteAssetCode) &&
                !x.IsDeleted)
            .ToListAsync(ct);

        var baseAccount = accounts.FirstOrDefault(x => x.AssetCode == pair.BaseAssetCode)
            ?? throw new InvalidOperationException($"A {pair.BaseAssetCode} financial account is required to trade this pair.");
        var quoteAccount = accounts.FirstOrDefault(x => x.AssetCode == pair.QuoteAssetCode)
            ?? throw new InvalidOperationException($"A {pair.QuoteAssetCode} financial account is required to trade this pair.");

        EnsureTradeAccount(baseAccount, ownerType, ownerId, pair.BaseAssetCode);
        EnsureTradeAccount(quoteAccount, ownerType, ownerId, pair.QuoteAssetCode);

        var order = new TradeOrder
        {
            Reference = GenerateReference("KXORD"),
            MarketplacePairId = pair.Id,
            MarketplacePair = pair,
            OwnerType = ownerType,
            OwnerId = ownerId,
            BaseFinancialAccountId = baseAccount.Id,
            BaseFinancialAccount = baseAccount,
            QuoteFinancialAccountId = quoteAccount.Id,
            QuoteFinancialAccount = quoteAccount,
            Side = request.Side,
            OrderType = request.OrderType,
            TimeInForce = request.TimeInForce,
            Status = TradeOrderStatus.PendingReservation,
            OriginalQuantity = request.Quantity,
            RemainingQuantity = request.Quantity,
            FilledQuantity = 0m,
            LimitPrice = request.LimitPrice,
            ExpiresAt = request.ExpiresAt,
            CreatedByUserId = actionedByUserId
        };

        await using (var tx = await _db.Database.BeginTransactionAsync(ct))
        {
            _db.TradeOrders.Add(order);
            await _db.SaveChangesAsync(ct);

            var reservationAccount = request.Side == TradeOrderSide.Sell ? baseAccount : quoteAccount;
            var reservationAmount = request.Side == TradeOrderSide.Sell
                ? request.Quantity
                : request.Quantity * request.LimitPrice!.Value;

            var reservation = await _reservationService.ReserveAsync(
                reservationAccount.Id,
                FinancialReservationType.MarketplaceTrade,
                nameof(TradeOrder),
                order.Id,
                reservationAmount,
                actionedByUserId,
                nameof(MarketplacePair),
                pair.Id,
                ct);

            order.ReservationId = reservation.Id;
            order.Reservation = reservation;
            order.Status = TradeOrderStatus.Open;
            order.OpenedAt = DateTime.UtcNow;
            if (order.TimeInForce == TradeOrderTimeInForce.ImmediateOrCancel)
                order.ExpiresAt = order.OpenedAt.Value.AddMinutes(1);
            order.LastUpdatedAt = DateTime.UtcNow;
            order.LastUpdatedByUserId = actionedByUserId;

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        await MatchAndCloseAsync(order,
            token => CancelOrderForOwnerAsync(ownerType, ownerId, actionedByUserId, order.Id, token), ct);

        return await GetOrderForOwnerAsync(ownerType, ownerId, order.Id, ct);
    }

    public async Task<TradeOrderDto> CancelOrderForOwnerAsync(
        FinancialAccountOwnerType ownerType,
        Guid ownerId,
        Guid? actionedByUserId,
        Guid orderId,
        CancellationToken ct = default)
    {
        _db.ChangeTracker.Clear();
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var order = await _db.TradeOrders
            .Include(x => x.MarketplacePair)
            .FirstOrDefaultAsync(x =>
                x.Id == orderId &&
                x.OwnerType == ownerType &&
                x.OwnerId == ownerId &&
                !x.IsDeleted,
                ct)
            ?? throw new InvalidOperationException("Trade order not found.");

        if (order.Status == TradeOrderStatus.Cancelled)
            return ToDto(order);

        if (order.Status is TradeOrderStatus.Filled or TradeOrderStatus.Expired or TradeOrderStatus.Rejected)
            throw new InvalidOperationException($"Order cannot be cancelled while its status is '{order.Status}'.");

        if (order.ReservationId.HasValue)
        {
            var releaseAmount = await CalculateCancellationReleaseAmountAsync(order, ct);
            if (releaseAmount > 0m)
            {
                await _reservationService.ReleaseAsync(
                    order.ReservationId.Value,
                    releaseAmount,
                    $"Marketplace order {order.Reference} cancelled.",
                    actionedByUserId,
                    ct);
            }
        }

        order.Status = TradeOrderStatus.Cancelled;
        order.CancelledAt = DateTime.UtcNow;
        order.CancellationReason = "Cancelled by owner.";
        order.LastUpdatedAt = DateTime.UtcNow;
        order.LastUpdatedByUserId = actionedByUserId;

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(order);
    }

    public async Task<TradeOrderDto> GetOrderForOwnerAsync(
        FinancialAccountOwnerType ownerType,
        Guid ownerId,
        Guid orderId,
        CancellationToken ct = default)
    {
        var order = await _db.TradeOrders
            .AsNoTracking()
            .Include(x => x.MarketplacePair)
            .FirstOrDefaultAsync(x =>
                x.Id == orderId &&
                x.OwnerType == ownerType &&
                x.OwnerId == ownerId &&
                !x.IsDeleted,
                ct)
            ?? throw new InvalidOperationException("Trade order not found.");

        return ToDto(order);
    }

    public async Task<PagedResult<TradeOrderDto>> GetOrdersForOwnerAsync(
        FinancialAccountOwnerType ownerType,
        Guid ownerId,
        int page = 1,
        int pageSize = 20,
        CancellationToken ct = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.TradeOrders
            .AsNoTracking()
            .Include(x => x.MarketplacePair)
            .Where(x => x.OwnerType == ownerType && x.OwnerId == ownerId && !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt);

        var total = await query.CountAsync(ct);
        var items = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        return new PagedResult<TradeOrderDto>
        {
            Items = items.Select(ToDto).ToList(),
            Meta = new PageMeta { Page = page, PageSize = pageSize, TotalItems = total }
        };
    }

    private async Task MatchAndCloseAsync(
        TradeOrder order,
        Func<CancellationToken, Task<TradeOrderDto>> cancel,
        CancellationToken ct)
    {
        var immediate = order.TimeInForce == TradeOrderTimeInForce.ImmediateOrCancel;
        // Reservation creation committed before matching. Do not reuse tracked rows
        // across the transaction boundary or assume an exception means no match.
        _db.ChangeTracker.Clear();
        try
        {
            await _matchingEngine.MatchOrderAsync(order.Id, ct);
        }
        catch
        {
            if (immediate)
            {
                try { await CloseImmediateRemainderAsync(order.Id, cancel); }
                catch (Exception cleanupError)
                {
                    // Expiry maintenance can retry the durable deadline. Preserve the
                    // original match exception and do not repeat the trade.
                    _logger.LogError(cleanupError,
                        "Immediate order {OrderId} needs expiry maintenance.", order.Id);
                }
            }
            throw;
        }

        if (immediate)
            await CloseImmediateRemainderAsync(order.Id, cancel);
    }

    private async Task CloseImmediateRemainderAsync(
        Guid orderId,
        Func<CancellationToken, Task<TradeOrderDto>> cancel)
    {
        // A disconnected client must not prevent release of unmatched funds.
        // Cancellation retains obligations for already committed, unsettled matches.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _db.ChangeTracker.Clear();
        var refreshed = await _db.TradeOrders.AsNoTracking()
            .FirstAsync(x => x.Id == orderId, cleanup.Token);
        if (refreshed.Status is TradeOrderStatus.Open or TradeOrderStatus.PartiallyFilled)
            await cancel(cleanup.Token);
    }

    private async Task<decimal> CalculateCancellationReleaseAmountAsync(TradeOrder order, CancellationToken ct)
    {
        if (!order.ReservationId.HasValue)
        {
            return 0m;
        }

        var reservation = await _db.FinancialReservations
            .AsNoTracking()
            .FirstAsync(x => x.Id == order.ReservationId.Value && !x.IsDeleted, ct);

        var alreadyClosed = reservation.CapturedAmount + reservation.ReleasedAmount;
        var availableToRelease = reservation.Amount - alreadyClosed;
        if (availableToRelease <= 0m)
        {
            return 0m;
        }

        decimal matchedObligation;
        if (order.Side == TradeOrderSide.Sell)
        {
            matchedObligation = await _db.TradeMatches
                .AsNoTracking()
                .Where(x =>
                    x.SellOrderId == order.Id &&
                    (x.Status == TradeMatchStatus.Matched ||
                     x.Status == TradeMatchStatus.SettlementPending) &&
                    !x.IsDeleted)
                .SumAsync(x => (decimal?)x.BaseQuantity, ct) ?? 0m;
        }
        else
        {
            matchedObligation = await _db.TradeMatches
                .AsNoTracking()
                .Where(x =>
                    x.BuyOrderId == order.Id &&
                    (x.Status == TradeMatchStatus.Matched ||
                     x.Status == TradeMatchStatus.SettlementPending) &&
                    !x.IsDeleted)
                .SumAsync(x => (decimal?)x.QuoteQuantity, ct) ?? 0m;
        }

        return Math.Max(0m, availableToRelease - matchedObligation);
    }

    private static void ValidatePairAndOrder(MarketplacePair pair, CreateTradeOrderRequestDto request)
    {
        if (pair.Status != MarketplacePairStatus.Active)
        {
            throw new InvalidOperationException("Marketplace pair is not active.");
        }

        if (!pair.BaseAsset.TradingEnabled || !pair.QuoteAsset.TradingEnabled)
        {
            throw new InvalidOperationException("Trading is disabled for one or more assets in this pair.");
        }

        if (string.Equals(pair.BaseAssetCode, pair.QuoteAssetCode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Marketplace pair base and quote assets must be different.");
        }

        if (request.Quantity <= 0m || request.Quantity < pair.MinimumOrderQuantity)
        {
            throw new InvalidOperationException($"Minimum order quantity is {pair.MinimumOrderQuantity} {pair.BaseAssetCode}.");
        }

        if (pair.MaximumOrderQuantity.HasValue && request.Quantity > pair.MaximumOrderQuantity.Value)
        {
            throw new InvalidOperationException($"Maximum order quantity is {pair.MaximumOrderQuantity.Value} {pair.BaseAssetCode}.");
        }

        EnsureIncrement(request.Quantity, pair.QuantityIncrement, "quantity");

        if (!request.LimitPrice.HasValue || request.LimitPrice.Value <= 0m)
        {
            throw new InvalidOperationException("A positive limit price is required.");
        }

        EnsureIncrement(request.LimitPrice.Value, pair.PriceIncrement, "price");

    }

    private static void EnsureIncrement(decimal value, decimal increment, string fieldName)
    {
        if (increment <= 0m)
        {
            throw new InvalidOperationException($"Marketplace pair {fieldName} increment is invalid.");
        }

        if (value % increment != 0m)
        {
            throw new InvalidOperationException($"Order {fieldName} must be a multiple of {increment}.");
        }
    }

    private static void EnsureTradeAccount(FinancialAccount account, Guid userId, string expectedAssetCode) =>
        EnsureTradeAccount(account, FinancialAccountOwnerType.User, userId, expectedAssetCode);

    private static void EnsureTradeAccount(
        FinancialAccount account,
        FinancialAccountOwnerType ownerType,
        Guid ownerId,
        string expectedAssetCode)
    {
        if (account.OwnerType != ownerType || account.OwnerId != ownerId)
        {
            throw new InvalidOperationException("Financial account ownership does not match the trading owner.");
        }

        if (!string.Equals(account.AssetCode, expectedAssetCode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Financial account asset does not match the marketplace pair.");
        }

        if (account.Status != FinancialAccountStatus.Active)
        {
            throw new InvalidOperationException($"The {account.AssetCode} financial account is not active.");
        }
    }

    private static TradeOrderDto ToDto(TradeOrder x) => new(
        x.Id,
        x.Reference,
        x.MarketplacePairId,
        x.MarketplacePair.Code,
        x.Side,
        x.OrderType,
        x.TimeInForce,
        x.Status,
        x.OriginalQuantity,
        x.RemainingQuantity,
        x.FilledQuantity,
        x.LimitPrice,
        x.AverageFillPrice,
        x.CreatedAt,
        x.OpenedAt,
        x.ExpiresAt);

    private static string GenerateReference(string prefix) =>
        $"{prefix}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..Math.Min(60, prefix.Length + 1 + 14 + 1 + 32)];
}
