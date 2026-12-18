using Microsoft.EntityFrameworkCore;
using OrderManagement.Api.Contracts.Products;
using OrderManagement.Api.Domain.Exceptions;
using OrderManagement.Api.Infrastructure.Persistence;

namespace OrderManagement.Api.Services;

public interface IProductService
{
    Task<IReadOnlyList<ProductResponse>> ListProductsAsync(CancellationToken cancellationToken = default);
    Task<ProductResponse> GetProductByIdAsync(Guid productId, CancellationToken cancellationToken = default);
}

public sealed class ProductService(AppDbContext dbContext) : IProductService
{
    public async Task<IReadOnlyList<ProductResponse>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        return await dbContext.Products
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .Select(p => new ProductResponse(
                p.Id,
                p.Name,
                p.StockQuantity,
                p.Price,
                p.CreatedAt,
                p.UpdatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<ProductResponse> GetProductByIdAsync(Guid productId, CancellationToken cancellationToken = default)
    {
        var product = await dbContext.Products
            .AsNoTracking()
            .Where(p => p.Id == productId)
            .Select(p => new ProductResponse(
                p.Id,
                p.Name,
                p.StockQuantity,
                p.Price,
                p.CreatedAt,
                p.UpdatedAt))
            .FirstOrDefaultAsync(cancellationToken);

        return product ?? throw new NotFoundException("Product", productId);
    }
}
