using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrderManagement.Api.Domain.Entities;
using OrderManagement.Api.Infrastructure.Persistence;

namespace OrderManagement.Tests.Integration;

[CollectionDefinition(Name)]
public sealed class PostgresTestCollection : ICollectionFixture<PostgresTestFixture>
{
    public const string Name = "PostgresIntegration";
}

public sealed class PostgresTestFixture : IAsyncLifetime
{
    private const string DefaultTestConnection =
        "Host=localhost;Port=5432;Database=order_management_test;Username=postgres;Password=postgres";

    public string ConnectionString { get; }
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public PostgresTestFixture()
    {
        ConnectionString = Environment.GetEnvironmentVariable("TEST_DB_CONNECTION") ?? DefaultTestConnection;
    }

    public async Task InitializeAsync()
    {
        await EnsureTestDatabaseExistsAsync();

        Factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = ConnectionString,
                        ["Database:AutoMigrate"] = "true",
                        ["Database:SeedSampleData"] = "false"
                    });
                });
            });

        // Trigger host initialization and migrations once
        using var client = Factory.CreateClient();
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }
    }

    public HttpClient CreateClient() => Factory.CreateClient();

    public async Task ResetDatabaseAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE order_items, orders, idempotency_records, products RESTART IDENTITY CASCADE;");
    }

    public async Task<Product> SeedProductAsync(string name, int stockQuantity, decimal price = 100_000m)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow;

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = name,
            StockQuantity = stockQuantity,
            Price = price,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    public async Task<int> GetProductStockAsync(Guid productId)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Products
            .AsNoTracking()
            .Where(p => p.Id == productId)
            .Select(p => p.StockQuantity)
            .SingleAsync();
    }

    public async Task<int> GetOrderCountAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Orders.CountAsync();
    }

    private async Task EnsureTestDatabaseExistsAsync()
    {
        var csb = new NpgsqlConnectionStringBuilder(ConnectionString);
        var targetDb = csb.Database ?? throw new InvalidOperationException("Database name missing in connection string.");

        var adminCsb = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Database = "postgres"
        };

        await using var conn = new NpgsqlConnection(adminCsb.ConnectionString);
        await conn.OpenAsync();

        await using var checkCmd = new NpgsqlCommand(
            "SELECT 1 FROM pg_database WHERE datname = @name", conn);
        checkCmd.Parameters.AddWithValue("name", targetDb);

        var exists = await checkCmd.ExecuteScalarAsync() is not null;
        if (!exists)
        {
            // Safe quoted identifier for test database creation
            var safeDbName = targetDb.Replace("\"", "\"\"");
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{safeDbName}\"", conn);
            await createCmd.ExecuteNonQueryAsync();
        }
    }
}
