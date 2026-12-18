using System.Net;
using System.Net.Http.Json;
using OrderManagement.Api.Contracts.Orders;
using OrderManagement.Api.Domain.Enums;

namespace OrderManagement.Tests.Integration;

[Collection(PostgresTestCollection.Name)]
public sealed class ConcurrencyTests(PostgresTestFixture fixture)
{
    /// <summary>
    /// Skenario A (Concurrent Stock Deduction):
    /// Stock = 15. Two users simultaneously submit orders requesting 10 units each.
    /// Exactly 1 must succeed and 1 must fail with 422 Insufficient Stock. Remaining stock = 5 (never negative).
    /// </summary>
    [Fact]
    public async Task ScenarioA_ConcurrentStockDeduction_TwoOrdersFor10WhenStockIs15_OnlyOneSucceeds()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Product X", stockQuantity: 15, price: 50_000m);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<HttpResponseMessage> SubmitOrderAsync(string customerId, string idemKey)
        {
            using var client = fixture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = JsonContent.Create(new CreateOrderRequest(
                    CustomerId: customerId,
                    ShippingAddress: "Jl. Test Concurrency No. 1",
                    Items: [new CreateOrderItemRequest(product.Id, 10)]))
            };
            request.Headers.Add("Idempotency-Key", idemKey);

            await startGate.Task;
            return await client.SendAsync(request);
        }

        var task1 = SubmitOrderAsync("USER-A", "scenario-a-key-1");
        var task2 = SubmitOrderAsync("USER-B", "scenario-a-key-2");

        startGate.SetResult();
        var responses = await Task.WhenAll(task1, task2);

        var createdCount = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        var rejectedCount = responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity);

        Assert.Equal(1, createdCount);
        Assert.Equal(1, rejectedCount);
        Assert.Equal(1, await fixture.GetOrderCountAsync());
        Assert.Equal(5, await fixture.GetProductStockAsync(product.Id));
    }

    /// <summary>
    /// High-contention extension of Scenario A:
    /// Stock = 15. 10 concurrent users each request 4 units.
    /// At most 3 orders can succeed (12 units deducted), remaining stock = 3 (never negative).
    /// </summary>
    [Fact]
    public async Task ScenarioA_HighContention_TenOrdersFor4WhenStockIs15_NeverGoesNegative()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Hot Product", stockQuantity: 15, price: 25_000m);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(1, 10).Select(async i =>
        {
            using var client = fixture.CreateClient();
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = JsonContent.Create(new CreateOrderRequest(
                    CustomerId: $"USER-{i}",
                    ShippingAddress: $"Address {i}",
                    Items: [new CreateOrderItemRequest(product.Id, 4)]))
            };
            req.Headers.Add("Idempotency-Key", $"stress-a-{i}");

            await startGate.Task;
            return await client.SendAsync(req);
        }).ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(tasks);

        var createdCount = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        var rejectedCount = responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity);
        var remainingStock = await fixture.GetProductStockAsync(product.Id);

        Assert.Equal(3, createdCount);
        Assert.Equal(7, rejectedCount);
        Assert.Equal(3, remainingStock);
        Assert.True(remainingStock >= 0);
    }

    /// <summary>
    /// Skenario B (Concurrent Status Update):
    /// Two admins simultaneously update the same Confirmed order: one to Shipped, one to Cancelled.
    /// Exactly 1 wins (200 OK), the other gets a clear conflict/transition error (409 or 422),
    /// and stock remains 100% consistent with whichever state won.
    /// </summary>
    [Fact]
    public async Task ScenarioB_ConcurrentStatusUpdate_ShippedVsCancelled_ExactlyOneWinsAndStockIsConsistent()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Product B", stockQuantity: 20);
        using var setupClient = fixture.CreateClient();

        // Create order of 5 units (stock 20 -> 15) and confirm it
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                "CUST-B", "Address B", [new CreateOrderItemRequest(product.Id, 5)]))
        };
        createReq.Headers.Add("Idempotency-Key", "scenario-b-setup");
        var created = await (await setupClient.SendAsync(createReq))
            .Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);

        var confirmRes = await setupClient.PatchAsJsonAsync(
            $"/api/orders/{created!.Id}/status",
            new UpdateOrderStatusRequest(OrderStatus.Confirmed));
        confirmRes.EnsureSuccessStatusCode();

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<HttpResponseMessage> AdminShipAsync()
        {
            using var client = fixture.CreateClient();
            await startGate.Task;
            return await client.PatchAsJsonAsync(
                $"/api/orders/{created.Id}/status",
                new UpdateOrderStatusRequest(OrderStatus.Shipped));
        }

        async Task<HttpResponseMessage> AdminCancelAsync()
        {
            using var client = fixture.CreateClient();
            await startGate.Task;
            return await client.PostAsync($"/api/orders/{created.Id}/cancel", null);
        }

        var shipTask = AdminShipAsync();
        var cancelTask = AdminCancelAsync();

        startGate.SetResult();
        var responses = await Task.WhenAll(shipTask, cancelTask);

        var winners = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var losers = responses.Where(r => r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity).ToList();

        Assert.Single(winners);
        Assert.Single(losers);

        var finalOrder = await setupClient.GetFromJsonAsync<OrderResponse>(
            $"/api/orders/{created.Id}",
            PostgresTestFixture.JsonOptions);
        var finalStock = await fixture.GetProductStockAsync(product.Id);

        if (finalOrder!.Status == OrderStatus.Shipped)
        {
            Assert.Equal(15, finalStock);
        }
        else
        {
            Assert.Equal(OrderStatus.Cancelled, finalOrder.Status);
            Assert.Equal(20, finalStock);
        }
    }

    /// <summary>
    /// Skenario C (Idempotent Create Under Race):
    /// Multiple POST /api/orders with the exact same Idempotency-Key arrive simultaneously before commit.
    /// System must create strictly 1 order, deduct stock only once, and return the same Order ID.
    /// </summary>
    [Fact]
    public async Task ScenarioC_IdempotentCreateUnderRace_SimultaneousSameKey_CreatesOnlyOneOrder()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Product C", stockQuantity: 15);

        const string sharedIdempotencyKey = "scenario-c-simultaneous-key";
        var payload = new CreateOrderRequest(
            CustomerId: "CUST-C",
            ShippingAddress: "Jl. Idempotent Race No. 99",
            Items: [new CreateOrderItemRequest(product.Id, 10)]);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(1, 5).Select(async _ =>
        {
            using var client = fixture.CreateClient();
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = JsonContent.Create(payload)
            };
            req.Headers.Add("Idempotency-Key", sharedIdempotencyKey);

            await startGate.Task;
            return await client.SendAsync(req);
        }).ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(tasks);

        // Every concurrent duplicate should cleanly resolve to the same created order (201)
        // without causing 500 or false 422 Insufficient Stock!
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));

        var orderIds = new HashSet<Guid>();
        foreach (var response in responses)
        {
            var body = await response.Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);
            Assert.NotNull(body);
            orderIds.Add(body.Id);
        }

        Assert.Single(orderIds);
        Assert.Equal(1, await fixture.GetOrderCountAsync());
        Assert.Equal(5, await fixture.GetProductStockAsync(product.Id));
    }

    /// <summary>
    /// Additional Race Condition #1: Concurrent Double Cancel (Double Restock Prevention).
    /// 5 admins click Cancel on the same Confirmed order simultaneously.
    /// Exactly 1 succeeds and stock is restored ONLY ONCE (never over-restocked).
    /// </summary>
    [Fact]
    public async Task AdditionalRace_ConcurrentDoubleCancel_RestoresStockOnlyOnce()
    {
        await fixture.ResetDatabaseAsync();
        var product = await fixture.SeedProductAsync("Product DoubleCancel", stockQuantity: 20);
        using var setupClient = fixture.CreateClient();

        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new CreateOrderRequest(
                "CUST-DC", "Address DC", [new CreateOrderItemRequest(product.Id, 8)]))
        };
        createReq.Headers.Add("Idempotency-Key", "double-cancel-setup");
        var created = await (await setupClient.SendAsync(createReq))
            .Content.ReadFromJsonAsync<OrderResponse>(PostgresTestFixture.JsonOptions);

        Assert.Equal(12, await fixture.GetProductStockAsync(product.Id));

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(1, 5).Select(async _ =>
        {
            using var client = fixture.CreateClient();
            await startGate.Task;
            return await client.PostAsync($"/api/orders/{created!.Id}/cancel", null);
        }).ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(tasks);

        var okCount = responses.Count(r => r.StatusCode == HttpStatusCode.OK);
        var failedCount = responses.Count(r => r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity);

        Assert.Equal(1, okCount);
        Assert.Equal(4, failedCount);
        Assert.Equal(20, await fixture.GetProductStockAsync(product.Id));
    }

    /// <summary>
    /// Additional Race Condition #2: Multi-Product Reverse-Order Deadlock Prevention.
    /// Concurrent orders requesting [A, B] and [B, A] must not deadlock because items are sorted by ProductId.
    /// </summary>
    [Fact]
    public async Task AdditionalRace_MultiProductReverseOrder_NoDeadlocksAndExactStock()
    {
        await fixture.ResetDatabaseAsync();
        var productA = await fixture.SeedProductAsync("Product A", stockQuantity: 100);
        var productB = await fixture.SeedProductAsync("Product B", stockQuantity: 100);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(1, 10).Select(async i =>
        {
            using var client = fixture.CreateClient();
            var items = i % 2 == 0
                ? new[] { new CreateOrderItemRequest(productA.Id, 2), new CreateOrderItemRequest(productB.Id, 3) }
                : new[] { new CreateOrderItemRequest(productB.Id, 3), new CreateOrderItemRequest(productA.Id, 2) };

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = JsonContent.Create(new CreateOrderRequest($"CUST-DL-{i}", "Address DL", items))
            };
            req.Headers.Add("Idempotency-Key", $"deadlock-test-{i}");

            await startGate.Task;
            return await client.SendAsync(req);
        }).ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(80, await fixture.GetProductStockAsync(productA.Id));
        Assert.Equal(70, await fixture.GetProductStockAsync(productB.Id));
    }
}
