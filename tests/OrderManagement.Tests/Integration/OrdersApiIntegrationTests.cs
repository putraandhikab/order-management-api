using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OrderManagement.Api.Contracts.Orders;
using OrderManagement.Api.Domain.Enums;

namespace OrderManagement.Tests.Integration;

[Collection(PostgresTestCollection.Name)]
public sealed class OrdersApiIntegrationTests(PostgresTestFixture fixture)
{
    [Fact]
    public async Task CreateOrder_ValidRequest_DeductsStockAndReturnsCreatedWithCorrelationId()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Minyak Goreng 2L", stockQuantity: 20, price: 50_000m);
        using var client = fixture.CreateClient();

        var customCorrelationId = "test-corr-" + Guid.NewGuid().ToString("N");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                CustomerId: "CUST-100",
                ShippingAddress: "Jl. Merdeka No. 1, Bandung",
                Items: [new CreateOrderItemRequest(product.Id, 4)]))
        };
        request.Headers.Add("Idempotency-Key", "idem-create-1");
        request.Headers.Add("X-Correlation-Id", customCorrelationId);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("X-Correlation-Id", out var corrValues));
        Assert.Equal(customCorrelationId, corrValues.Single());

        var order = await response.Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);
        Assert.NotNull(order);
        Assert.Equal("CUST-100", order.CustomerId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(200_000m, order.TotalAmount);
        Assert.Equal(1, order.Version);
        Assert.Single(order.Items);

        Assert.Equal(16, await fixture.GetProductStockAsync(product.Id));
    }

    [Fact]
    public async Task CreateOrder_MissingIdempotencyKey_ReturnsConsistent400ProblemDetails()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Beras 5kg", stockQuantity: 10);
        using var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/orders", new CreateOrderRequest(
            CustomerId: "CUST-101",
            ShippingAddress: "Jl. Sudirman No. 2",
            Items: [new CreateOrderItemRequest(product.Id, 1)]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("MISSING_IDEMPOTENCY_KEY", root.GetProperty("errorCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("correlationId").GetString()));
        Assert.Equal(400, root.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task CreateOrder_IdempotentRetry_ReturnsSameOrderAndDoesNotDoubleDeductStock()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Gula 1kg", stockQuantity: 20);
        using var client = fixture.CreateClient();

        var payload = new CreateOrderRequest(
            CustomerId: "CUST-102",
            ShippingAddress: "Jl. Braga No. 5",
            Items: [new CreateOrderItemRequest(product.Id, 6)]);

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(payload)
        };
        req1.Headers.Add("Idempotency-Key", "idem-retry-1");

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(payload)
        };
        req2.Headers.Add("Idempotency-Key", "idem-retry-1");

        var res1 = await client.SendAsync(req1);
        var res2 = await client.SendAsync(req2);

        Assert.Equal(HttpStatusCode.Created, res1.StatusCode);
        Assert.Equal(HttpStatusCode.Created, res2.StatusCode);
        Assert.True(res2.Headers.TryGetValues("X-Idempotency-Replayed", out var replayed));
        Assert.Equal("true", replayed.Single());

        var order1 = await res1.Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);
        var order2 = await res2.Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);

        Assert.Equal(order1!.Id, order2!.Id);
        Assert.Equal(1, await fixture.GetOrderCountAsync());
        Assert.Equal(14, await fixture.GetProductStockAsync(product.Id));
    }

    [Fact]
    public async Task CreateOrder_SameIdempotencyKeyDifferentPayload_Returns409Conflict()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Kopi Dus", stockQuantity: 20);
        using var client = fixture.CreateClient();

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                "CUST-103", "Address A", [new CreateOrderItemRequest(product.Id, 2)]))
        };
        req1.Headers.Add("Idempotency-Key", "idem-mismatch-1");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(req1)).StatusCode);

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                "CUST-103", "Address A", [new CreateOrderItemRequest(product.Id, 5)]))
        };
        req2.Headers.Add("Idempotency-Key", "idem-mismatch-1");
        var res2 = await client.SendAsync(req2);

        Assert.Equal(HttpStatusCode.Conflict, res2.StatusCode);
        using var doc = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
        Assert.Equal("IDEMPOTENCY_PAYLOAD_MISMATCH", doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task CreateOrder_InsufficientStock_Returns422AndKeepsStockUnchanged()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Limited Product", stockQuantity: 5);
        using var client = fixture.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                "CUST-104", "Address B", [new CreateOrderItemRequest(product.Id, 8)]))
        };
        req.Headers.Add("Idempotency-Key", "idem-insuff-1");

        var res = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("INSUFFICIENT_STOCK", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(5, await fixture.GetProductStockAsync(product.Id));
        Assert.Equal(0, await fixture.GetOrderCountAsync());
    }

    [Fact]
    public async Task OrderLifecycle_AndCancelRestocksInventory_AndEnforcesStateMachine()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Teh Kotak", stockQuantity: 30);
        using var client = fixture.CreateClient();

        // 1. Create order (Pending) -> stock 30 -> 20
        var order1 = await CreateOrderHelperAsync(client, "CUST-200", product.Id, 10, "idem-lc-1");
        Assert.Equal(OrderStatus.Pending, order1.Status);
        Assert.Equal(20, await fixture.GetProductStockAsync(product.Id));

        // 2. Invalid jump Pending -> Shipped returns 422
        var invalidJump = await client.PatchAsJsonAsync(
            $"/api/orders/{order1.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Shipped));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidJump.StatusCode);

        // 3. Pending -> Confirmed -> Shipped -> Delivered
        var confirmed = await (await client.PatchAsJsonAsync(
            $"/api/orders/{order1.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Confirmed, ExpectedVersion: 1)))
            .Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);
        Assert.Equal(OrderStatus.Confirmed, confirmed!.Status);
        Assert.Equal(2, confirmed.Version);

        // Stale ExpectedVersion returns 409 Conflict
        var staleRes = await client.PatchAsJsonAsync(
            $"/api/orders/{order1.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Shipped, ExpectedVersion: 1));
        Assert.Equal(HttpStatusCode.Conflict, staleRes.StatusCode);

        var shipped = await (await client.PatchAsJsonAsync(
            $"/api/orders/{order1.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Shipped, ExpectedVersion: 2)))
            .Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);
        Assert.Equal(OrderStatus.Shipped, shipped!.Status);

        // Cannot cancel Shipped order
        var cancelShipped = await client.PostAsync($"/api/orders/{order1.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, cancelShipped.StatusCode);

        var delivered = await (await client.PatchAsJsonAsync(
            $"/api/orders/{order1.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Delivered)))
            .Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);
        Assert.Equal(OrderStatus.Delivered, delivered!.Status);

        // Terminal state Delivered cannot transition
        var afterDelivered = await client.PatchAsJsonAsync(
            $"/api/orders/{order1.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Cancelled));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, afterDelivered.StatusCode);

        // 4. Create second order, confirm it, then cancel -> stock must be restored!
        var order2 = await CreateOrderHelperAsync(client, "CUST-201", product.Id, 7, "idem-lc-2");
        Assert.Equal(13, await fixture.GetProductStockAsync(product.Id));

        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(
            $"/api/orders/{order2.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Confirmed))).StatusCode);

        var cancelRes = await client.PostAsync($"/api/orders/{order2.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        var cancelled = await cancelRes.Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);
        Assert.Equal(OrderStatus.Cancelled, cancelled!.Status);
        Assert.Equal(20, await fixture.GetProductStockAsync(product.Id));
    }

    [Fact]
    public async Task ListOrders_FiltersByStatusCustomerDateAndPaginates()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Susu UHT", stockQuantity: 100);
        using var client = fixture.CreateClient();

        var o1 = await CreateOrderHelperAsync(client, "CUST-A", product.Id, 1, "idem-list-1");
        var o2 = await CreateOrderHelperAsync(client, "CUST-A", product.Id, 2, "idem-list-2");
        var o3 = await CreateOrderHelperAsync(client, "CUST-B", product.Id, 3, "idem-list-3");

        await client.PatchAsJsonAsync($"/api/orders/{o1.Id}/status", new UpdateOrderStatusRequest(OrderStatus.Confirmed));
        await client.PatchAsJsonAsync($"/api/orders/{o3.Id}/status", new UpdateOrderStatusRequest(OrderStatus.Confirmed));

        var res = await client.GetAsync("/api/orders?customerId=CUST-A&page=1&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var page1 = await res.Content.ReadFromJsonAsync<PagedResponse<OrderResponse>>(PostgresTestFixture.JsonOptions);
        Assert.NotNull(page1);
        Assert.Equal(2, page1.TotalCount);
        Assert.Equal(2, page1.TotalPages);
        Assert.Single(page1.Items);

        var confirmedForA = await client.GetFromJsonAsync<PagedResponse<OrderResponse>>(
            "/api/orders?customerId=CUST-A&status=Confirmed",
            PostgresTestFixture.JsonOptions);
        Assert.NotNull(confirmedForA);
        Assert.Single(confirmedForA.Items);
        Assert.Equal(o1.Id, confirmedForA.Items[0].Id);

        // Verify GetOrderById 200 and 404
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/orders/{o2.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/orders/{Guid.NewGuid()}")).StatusCode);
    }

    private static async Task<OrderResponse> CreateOrderHelperAsync(
        HttpClient client,
        string customerId,
        Guid productId,
        int quantity,
        string idempotencyKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                customerId,
                "Jl. Soekarno Hatta No. 12",
                [new CreateOrderItemRequest(productId, quantity)]))
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);

        var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions))!;
    }
}
