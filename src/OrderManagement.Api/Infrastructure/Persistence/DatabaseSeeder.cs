using Microsoft.EntityFrameworkCore;
using OrderManagement.Api.Domain.Entities;

namespace OrderManagement.Api.Infrastructure.Persistence;

public static class DatabaseSeeder
{
    public static async Task SeedAsync(AppDbContext dbContext, CancellationToken cancellationToken = default)
    {
        if (await dbContext.Products.AnyAsync(cancellationToken))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        var products = new List<Product>
        {
            new()
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Name = "Minyak Goreng 2L (Karton)",
                StockQuantity = 100,
                Price = 240000m,
                CreatedAt = now,
                UpdatedAt = now
            },
            new()
            {
                Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                Name = "Beras Premium 5kg",
                StockQuantity = 50,
                Price = 75000m,
                CreatedAt = now,
                UpdatedAt = now
            },
            new()
            {
                Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                Name = "Gula Pasir 1kg (Bal)",
                StockQuantity = 15,
                Price = 185000m,
                CreatedAt = now,
                UpdatedAt = now
            },
            new()
            {
                Id = Guid.Parse("44444444-4444-4444-4444-444444444444"),
                Name = "Kopi Sachet (Dus)",
                StockQuantity = 80,
                Price = 120000m,
                CreatedAt = now,
                UpdatedAt = now
            }
        };

        dbContext.Products.AddRange(products);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
