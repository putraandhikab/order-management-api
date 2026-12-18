using OrderManagement.Api.Contracts.Orders;

namespace OrderManagement.Tests.Unit;

public sealed class OrderValidatorsTests
{
    private readonly CreateOrderRequestValidator _createValidator = new();
    private readonly ListOrdersQueryValidator _listValidator = new();

    [Fact]
    public void CreateOrderValidator_ValidRequest_Passes()
    {
        var request = new CreateOrderRequest(
            CustomerId: "CUST-001",
            ShippingAddress: "Jl. Asia Afrika No. 10, Bandung",
            Items: [new CreateOrderItemRequest(Guid.NewGuid(), 5)]);

        var result = _createValidator.Validate(request);
        Assert.True(result.IsValid);
    }

    [Fact]
    public void CreateOrderValidator_InvalidRequest_FailsWithExpectedProperties()
    {
        var request = new CreateOrderRequest(
            CustomerId: "",
            ShippingAddress: "",
            Items: [new CreateOrderItemRequest(Guid.Empty, 0)]);

        var result = _createValidator.Validate(request);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(CreateOrderRequest.CustomerId));
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(CreateOrderRequest.ShippingAddress));
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("ProductId"));
        Assert.Contains(result.Errors, e => e.PropertyName.Contains("Quantity"));
    }

    [Fact]
    public void ListOrdersValidator_InvalidDateRangeAndPagination_Fails()
    {
        var query = new ListOrdersQuery
        {
            Page = 0,
            PageSize = 500,
            FromDate = DateTimeOffset.UtcNow,
            ToDate = DateTimeOffset.UtcNow.AddDays(-1)
        };

        var result = _listValidator.Validate(query);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(ListOrdersQuery.Page));
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(ListOrdersQuery.PageSize));
        Assert.Contains(result.Errors, e => e.PropertyName == "dateRange");
    }
}
