using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OrderManagement.Api.Contracts.Orders;
using OrderManagement.Api.Domain.Entities;
using OrderManagement.Api.Domain.Enums;
using OrderManagement.Api.Domain.Exceptions;
using OrderManagement.Api.Infrastructure.Persistence;

namespace OrderManagement.Api.Services;

public sealed class OrderService(
    AppDbContext dbContext,
    IValidator<CreateOrderRequest> createValidator,
    IValidator<UpdateOrderStatusRequest> updateStatusValidator,
    IValidator<ListOrdersQuery> listQueryValidator,
    ILogger<OrderService> logger) : IOrderService
{
    private static readonly JsonSerializerOptions IdempotencyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<CreateOrderResult> CreateOrderAsync(
        CreateOrderRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new BadRequestException(
                "The 'Idempotency-Key' header is required for creating orders.",
                "MISSING_IDEMPOTENCY_KEY");
        }

        var normalizedKey = idempotencyKey.Trim();
        if (normalizedKey.Length > 128)
        {
            throw new BadRequestException(
                "The 'Idempotency-Key' header must not exceed 128 characters.",
                "INVALID_IDEMPOTENCY_KEY");
        }

        await createValidator.ValidateAndThrowAsync(request, cancellationToken);

        // Merge duplicate productIds and sort ascending by ProductId to enforce
        // a deterministic lock ordering and prevent multi-product deadlocks.
        var normalizedItems = request.Items
            .GroupBy(i => i.ProductId)
            .Select(g => new { ProductId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .OrderBy(i => i.ProductId)
            .ToList();

        var normalizedCustomerId = request.CustomerId.Trim();
        var normalizedAddress = request.ShippingAddress.Trim();
        var requestHash = ComputeRequestHash(
            normalizedCustomerId,
            normalizedAddress,
            normalizedItems.Select(i => (i.ProductId, i.Quantity)));

        // Fast-path idempotency check for retries after completion.
        var existingRecord = await dbContext.IdempotencyRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Key == normalizedKey, cancellationToken);

        if (existingRecord is not null)
        {
            return HandleExistingIdempotencyRecord(existingRecord, requestHash, normalizedKey);
        }

        logger.LogInformation(
            "Creating order for CustomerId={CustomerId} with {ItemCount} distinct product(s). IdempotencyKey={IdempotencyKey}",
            normalizedCustomerId,
            normalizedItems.Count,
            normalizedKey);

        await using var transaction = await dbContext.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            var now = DateTimeOffset.UtcNow;

            // Step 1 (Scenario C protection): Claim idempotency key FIRST inside the transaction.
            // PostgreSQL unique index on idempotency_records.key serializes concurrent requests with
            // the same key before any stock deduction happens. If TX1 commits, TX2 receives 23505
            // and safely replays TX1's committed response.
            var idempotencyRecord = new IdempotencyRecord
            {
                Id = Guid.NewGuid(),
                Key = normalizedKey,
                RequestHash = requestHash,
                Status = IdempotencyStatus.Processing,
                CreatedAt = now
            };

            dbContext.IdempotencyRecords.Add(idempotencyRecord);
            await dbContext.SaveChangesAsync(cancellationToken);

            // Step 2: Verify all products exist.
            var productIds = normalizedItems.Select(i => i.ProductId).ToList();
            var productsById = await dbContext.Products
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            foreach (var item in normalizedItems)
            {
                if (!productsById.ContainsKey(item.ProductId))
                {
                    throw new NotFoundException("Product", item.ProductId);
                }
            }

            // Step 3 (Scenario A protection): Atomic conditional SQL stock deduction in sorted ProductId order.
            // PostgreSQL acquires a row-level exclusive lock and re-evaluates `stock_quantity >= qty`
            // against the latest committed row, guaranteeing stock can never go negative.
            var orderId = Guid.NewGuid();
            var orderItems = new List<OrderItem>(normalizedItems.Count);
            decimal totalAmount = 0m;

            foreach (var item in normalizedItems)
            {
                var product = productsById[item.ProductId];

                var rowsAffected = await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     UPDATE products
                     SET stock_quantity = stock_quantity - {item.Quantity},
                         updated_at = {now}
                     WHERE id = {item.ProductId}
                       AND stock_quantity >= {item.Quantity}
                     """,
                    cancellationToken);

                if (rowsAffected == 0)
                {
                    var currentStock = await dbContext.Products
                        .AsNoTracking()
                        .Where(p => p.Id == item.ProductId)
                        .Select(p => p.StockQuantity)
                        .FirstOrDefaultAsync(cancellationToken);

                    logger.LogWarning(
                        "Insufficient stock for ProductId={ProductId} ({ProductName}). Requested={Requested}, Available={Available}",
                        item.ProductId,
                        product.Name,
                        item.Quantity,
                        currentStock);

                    throw new InsufficientStockException(
                        item.ProductId,
                        product.Name,
                        item.Quantity,
                        currentStock);
                }

                var lineTotal = product.Price * item.Quantity;
                totalAmount += lineTotal;

                orderItems.Add(new OrderItem
                {
                    Id = Guid.NewGuid(),
                    OrderId = orderId,
                    ProductId = item.ProductId,
                    ProductName = product.Name,
                    Quantity = item.Quantity,
                    UnitPrice = product.Price,
                    LineTotal = lineTotal
                });
            }

            // Step 4: Persist order and mark idempotency record completed with cached response.
            var order = new Order
            {
                Id = orderId,
                CustomerId = normalizedCustomerId,
                ShippingAddress = normalizedAddress,
                Status = OrderStatus.Pending,
                TotalAmount = totalAmount,
                IdempotencyKey = normalizedKey,
                Version = 1,
                CreatedAt = now,
                UpdatedAt = now,
                Items = orderItems
            };

            var response = MapToResponse(order);

            idempotencyRecord.Status = IdempotencyStatus.Completed;
            idempotencyRecord.OrderId = order.Id;
            idempotencyRecord.ResponseStatusCode = StatusCodes.Status201Created;
            idempotencyRecord.ResponseBody = JsonSerializer.Serialize(response, IdempotencyJsonOptions);
            idempotencyRecord.CompletedAt = now;

            dbContext.Orders.Add(order);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            logger.LogInformation(
                "Order created successfully. OrderId={OrderId}, CustomerId={CustomerId}, TotalAmount={TotalAmount}, IdempotencyKey={IdempotencyKey}",
                order.Id,
                order.CustomerId,
                order.TotalAmount,
                normalizedKey);

            return new CreateOrderResult(response, IsReplayed: false);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex, "ux_idempotency_records_key"))
        {
            await transaction.RollbackAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();

            logger.LogWarning(
                "Concurrent duplicate create detected for IdempotencyKey={IdempotencyKey}. Resolving from committed record.",
                normalizedKey);

            var committedRecord = await dbContext.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Key == normalizedKey, cancellationToken);

            if (committedRecord is not null)
            {
                return HandleExistingIdempotencyRecord(committedRecord, requestHash, normalizedKey);
            }

            throw new IdempotencyConflictException(
                "A concurrent request with the same Idempotency-Key conflicted. Please retry.",
                "IDEMPOTENCY_CONFLICT");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<OrderResponse> GetOrderByIdAsync(
        Guid orderId,
        CancellationToken cancellationToken = default)
    {
        var order = await dbContext.Orders
            .AsNoTracking()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

        if (order is null)
        {
            throw new NotFoundException("Order", orderId);
        }

        return MapToResponse(order);
    }

    public async Task<PagedResponse<OrderResponse>> ListOrdersAsync(
        ListOrdersQuery query,
        CancellationToken cancellationToken = default)
    {
        await listQueryValidator.ValidateAndThrowAsync(query, cancellationToken);

        IQueryable<Order> ordersQuery = dbContext.Orders
            .AsNoTracking()
            .Include(o => o.Items);

        if (query.Status.HasValue)
        {
            ordersQuery = ordersQuery.Where(o => o.Status == query.Status.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.CustomerId))
        {
            var customerId = query.CustomerId.Trim();
            ordersQuery = ordersQuery.Where(o => o.CustomerId == customerId);
        }

        if (query.FromDate.HasValue)
        {
            var fromUtc = query.FromDate.Value.ToUniversalTime();
            ordersQuery = ordersQuery.Where(o => o.CreatedAt >= fromUtc);
        }

        if (query.ToDate.HasValue)
        {
            var toUtc = query.ToDate.Value.ToUniversalTime();
            ordersQuery = ordersQuery.Where(o => o.CreatedAt <= toUtc);
        }

        var totalCount = await ordersQuery.CountAsync(cancellationToken);

        var orders = await ordersQuery
            .OrderByDescending(o => o.CreatedAt)
            .ThenByDescending(o => o.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var totalPages = totalCount == 0
            ? 0
            : (int)Math.Ceiling(totalCount / (double)query.PageSize);

        return new PagedResponse<OrderResponse>(
            Items: orders.Select(MapToResponse).ToList(),
            Page: query.Page,
            PageSize: query.PageSize,
            TotalCount: totalCount,
            TotalPages: totalPages);
    }

    public async Task<OrderResponse> UpdateOrderStatusAsync(
        Guid orderId,
        UpdateOrderStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        await updateStatusValidator.ValidateAndThrowAsync(request, cancellationToken);

        return await TransitionOrderStatusCoreAsync(
            orderId,
            request.Status,
            request.ExpectedVersion,
            cancellationToken);
    }

    public Task<OrderResponse> CancelOrderAsync(
        Guid orderId,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        if (expectedVersion.HasValue && expectedVersion.Value <= 0)
        {
            throw new BadRequestException("ExpectedVersion must be greater than 0 when provided.");
        }

        return TransitionOrderStatusCoreAsync(
            orderId,
            OrderStatus.Cancelled,
            expectedVersion,
            cancellationToken);
    }

    private async Task<OrderResponse> TransitionOrderStatusCoreAsync(
        Guid orderId,
        OrderStatus targetStatus,
        int? expectedVersion,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Attempting order status transition. OrderId={OrderId}, TargetStatus={TargetStatus}, ExpectedVersion={ExpectedVersion}",
            orderId,
            targetStatus,
            expectedVersion);

        await using var transaction = await dbContext.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            var order = await dbContext.Orders
                .AsNoTracking()
                .Include(o => o.Items)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order is null)
            {
                throw new NotFoundException("Order", orderId);
            }

            if (expectedVersion.HasValue && order.Version != expectedVersion.Value)
            {
                logger.LogWarning(
                    "Optimistic concurrency version mismatch for OrderId={OrderId}. ExpectedVersion={ExpectedVersion}, CurrentVersion={CurrentVersion}",
                    orderId,
                    expectedVersion.Value,
                    order.Version);

                throw new ConcurrencyConflictException(
                    $"Order '{orderId}' has been modified by another request. Expected version {expectedVersion.Value}, but current version is {order.Version}.");
            }

            if (!OrderStatusTransitions.CanTransition(order.Status, targetStatus))
            {
                logger.LogWarning(
                    "Invalid status transition rejected for OrderId={OrderId}. CurrentStatus={CurrentStatus}, TargetStatus={TargetStatus}",
                    orderId,
                    order.Status,
                    targetStatus);

                throw new InvalidStatusTransitionException(order.Status, targetStatus);
            }

            var now = DateTimeOffset.UtcNow;
            var currentStatusStr = order.Status.ToString();
            var targetStatusStr = targetStatus.ToString();

            // Scenario B & Double-Cancel protection:
            // Atomic conditional UPDATE checking both current version and current status.
            // If two admins update concurrently, PostgreSQL row lock ensures only one gets rowsAffected == 1.
            var rowsAffected = await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE orders
                 SET status = {targetStatusStr},
                     version = version + 1,
                     updated_at = {now}
                 WHERE id = {orderId}
                   AND version = {order.Version}
                   AND status = {currentStatusStr}
                 """,
                cancellationToken);

            if (rowsAffected == 0)
            {
                logger.LogWarning(
                    "Concurrent status update conflict detected on OrderId={OrderId}. Attempted {FromStatus} -> {ToStatus} at Version={Version}",
                    orderId,
                    order.Status,
                    targetStatus,
                    order.Version);

                throw new ConcurrencyConflictException(
                    $"Order '{orderId}' was concurrently modified by another request. Please refresh the order and try again.");
            }

            // If transitioning to Cancelled, atomically restore stock in sorted ProductId order.
            // Because rowsAffected == 1 is guaranteed for only ONE winner, stock can never be double-restocked.
            // Using atomic SQL increment avoids lost updates against concurrent stock deductions.
            if (targetStatus == OrderStatus.Cancelled)
            {
                foreach (var item in order.Items.OrderBy(i => i.ProductId))
                {
                    await dbContext.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                         UPDATE products
                         SET stock_quantity = stock_quantity + {item.Quantity},
                             updated_at = {now}
                         WHERE id = {item.ProductId}
                         """,
                        cancellationToken);
                }

                logger.LogInformation(
                    "Restored stock for cancelled OrderId={OrderId} ({ItemCount} product(s)).",
                    orderId,
                    order.Items.Count);
            }

            await transaction.CommitAsync(cancellationToken);

            var updatedOrder = await dbContext.Orders
                .AsNoTracking()
                .Include(o => o.Items)
                .FirstAsync(o => o.Id == orderId, cancellationToken);

            logger.LogInformation(
                "Order status transitioned successfully. OrderId={OrderId}, FromStatus={FromStatus}, ToStatus={ToStatus}, NewVersion={NewVersion}",
                orderId,
                order.Status,
                updatedOrder.Status,
                updatedOrder.Version);

            return MapToResponse(updatedOrder);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private CreateOrderResult HandleExistingIdempotencyRecord(
        IdempotencyRecord record,
        string requestHash,
        string idempotencyKey)
    {
        if (!string.Equals(record.RequestHash, requestHash, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Idempotency key reused with different payload. IdempotencyKey={IdempotencyKey}",
                idempotencyKey);

            throw new IdempotencyConflictException(
                "This Idempotency-Key was already used with a different request payload.",
                "IDEMPOTENCY_PAYLOAD_MISMATCH");
        }

        if (record.Status == IdempotencyStatus.Completed && !string.IsNullOrWhiteSpace(record.ResponseBody))
        {
            var cachedOrder = JsonSerializer.Deserialize<OrderResponse>(
                record.ResponseBody,
                IdempotencyJsonOptions);

            if (cachedOrder is not null)
            {
                logger.LogInformation(
                    "Replaying idempotent order response. IdempotencyKey={IdempotencyKey}, OrderId={OrderId}",
                    idempotencyKey,
                    cachedOrder.Id);

                return new CreateOrderResult(cachedOrder, IsReplayed: true);
            }
        }

        throw new IdempotencyConflictException(
            "A request with this Idempotency-Key is currently being processed. Please retry shortly.",
            "IDEMPOTENCY_IN_PROGRESS");
    }

    private static string ComputeRequestHash(
        string customerId,
        string shippingAddress,
        IEnumerable<(Guid ProductId, int Quantity)> normalizedItems)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            CustomerId = customerId,
            ShippingAddress = shippingAddress,
            Items = normalizedItems.Select(i => new { i.ProductId, i.Quantity })
        });

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hashBytes);
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException exception, string constraintName)
    {
        if (exception.InnerException is PostgresException pgEx &&
            pgEx.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return string.IsNullOrEmpty(constraintName) ||
                   string.Equals(pgEx.ConstraintName, constraintName, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static OrderResponse MapToResponse(Order order) =>
        new(
            Id: order.Id,
            CustomerId: order.CustomerId,
            ShippingAddress: order.ShippingAddress,
            Status: order.Status,
            TotalAmount: order.TotalAmount,
            Version: order.Version,
            CreatedAt: order.CreatedAt,
            UpdatedAt: order.UpdatedAt,
            Items: order.Items
                .OrderBy(i => i.ProductId)
                .Select(i => new OrderItemResponse(
                    Id: i.Id,
                    ProductId: i.ProductId,
                    ProductName: i.ProductName,
                    Quantity: i.Quantity,
                    UnitPrice: i.UnitPrice,
                    LineTotal: i.LineTotal))
                .ToList());
}
