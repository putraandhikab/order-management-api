using OrderManagement.Api.Domain.Enums;

namespace OrderManagement.Api.Contracts.Orders;

public sealed record CreateOrderRequest(
    string CustomerId,
    string ShippingAddress,
    IReadOnlyList<CreateOrderItemRequest> Items);

public sealed record CreateOrderItemRequest(
    Guid ProductId,
    int Quantity);

public sealed record UpdateOrderStatusRequest(
    OrderStatus Status,
    int? ExpectedVersion = null);

public sealed record CancelOrderRequest(
    int? ExpectedVersion = null);

public sealed class ListOrdersQuery
{
    public OrderStatus? Status { get; init; }
    public string? CustomerId { get; init; }
    public DateTimeOffset? FromDate { get; init; }
    public DateTimeOffset? ToDate { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

public sealed record OrderResponse(
    Guid Id,
    string CustomerId,
    string ShippingAddress,
    OrderStatus Status,
    decimal TotalAmount,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<OrderItemResponse> Items);

public sealed record OrderItemResponse(
    Guid Id,
    Guid ProductId,
    string ProductName,
    int Quantity,
    decimal UnitPrice,
    decimal LineTotal);

public sealed record PagedResponse<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages);

public sealed record CreateOrderResult(
    OrderResponse Order,
    bool IsReplayed);
