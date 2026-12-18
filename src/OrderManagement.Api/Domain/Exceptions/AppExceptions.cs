using OrderManagement.Api.Domain.Enums;

namespace OrderManagement.Api.Domain.Exceptions;

public abstract class AppException(
    int statusCode,
    string errorCode,
    string title,
    string message,
    IDictionary<string, object?>? extensions = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string ErrorCode { get; } = errorCode;
    public string Title { get; } = title;
    public IDictionary<string, object?>? Extensions { get; } = extensions;
}

public sealed class NotFoundException(string resource, object identifier)
    : AppException(
        StatusCodes.Status404NotFound,
        "RESOURCE_NOT_FOUND",
        "Resource Not Found",
        $"{resource} with identifier '{identifier}' was not found.");

public sealed class BadRequestException(string message, string errorCode = "BAD_REQUEST")
    : AppException(
        StatusCodes.Status400BadRequest,
        errorCode,
        "Bad Request",
        message);

public sealed class InsufficientStockException(Guid productId, string productName, int requestedQuantity, int availableQuantity)
    : AppException(
        StatusCodes.Status422UnprocessableEntity,
        "INSUFFICIENT_STOCK",
        "Insufficient Stock",
        $"Insufficient stock for product '{productName}' ({productId}). Requested: {requestedQuantity}, Available: {availableQuantity}.",
        new Dictionary<string, object?>
        {
            ["productId"] = productId,
            ["productName"] = productName,
            ["requestedQuantity"] = requestedQuantity,
            ["availableQuantity"] = availableQuantity
        });

public sealed class InvalidStatusTransitionException(OrderStatus currentStatus, OrderStatus targetStatus)
    : AppException(
        StatusCodes.Status422UnprocessableEntity,
        "INVALID_STATUS_TRANSITION",
        "Invalid Order Status Transition",
        $"Cannot transition order from '{currentStatus}' to '{targetStatus}'.",
        new Dictionary<string, object?>
        {
            ["currentStatus"] = currentStatus.ToString(),
            ["targetStatus"] = targetStatus.ToString(),
            ["allowedTransitions"] = OrderStatusTransitions.GetAllowedTransitions(currentStatus)
                .Select(s => s.ToString())
                .ToArray()
        });

public sealed class ConcurrencyConflictException(string message, string errorCode = "CONCURRENCY_CONFLICT")
    : AppException(
        StatusCodes.Status409Conflict,
        errorCode,
        "Concurrency Conflict",
        message);

public sealed class IdempotencyConflictException(string message, string errorCode)
    : AppException(
        StatusCodes.Status409Conflict,
        errorCode,
        "Idempotency Conflict",
        message);
