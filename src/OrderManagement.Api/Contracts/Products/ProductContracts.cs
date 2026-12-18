namespace OrderManagement.Api.Contracts.Products;

public sealed record ProductResponse(
    Guid Id,
    string Name,
    int StockQuantity,
    decimal Price,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
