using OrderManagement.Api.Contracts.Orders;

namespace OrderManagement.Api.Services;

public interface IOrderService
{
    Task<CreateOrderResult> CreateOrderAsync(
        CreateOrderRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<OrderResponse> GetOrderByIdAsync(
        Guid orderId,
        CancellationToken cancellationToken = default);

    Task<PagedResponse<OrderResponse>> ListOrdersAsync(
        ListOrdersQuery query,
        CancellationToken cancellationToken = default);

    Task<OrderResponse> UpdateOrderStatusAsync(
        Guid orderId,
        UpdateOrderStatusRequest request,
        CancellationToken cancellationToken = default);

    Task<OrderResponse> CancelOrderAsync(
        Guid orderId,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default);
}
