using Microsoft.EntityFrameworkCore;
using OrderManagement.Api.Domain.Entities;

namespace OrderManagement.Api.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Product>(entity =>
        {
            entity.ToTable("products", t =>
            {
                t.HasCheckConstraint("ck_products_stock_non_negative", "stock_quantity >= 0");
                t.HasCheckConstraint("ck_products_price_non_negative", "price >= 0");
            });

            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasColumnName("id");
            entity.Property(p => p.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(p => p.StockQuantity).HasColumnName("stock_quantity").IsRequired();
            entity.Property(p => p.Price).HasColumnName("price").HasPrecision(18, 2).IsRequired();
            entity.Property(p => p.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(p => p.UpdatedAt).HasColumnName("updated_at").IsRequired();
        });

        modelBuilder.Entity<Order>(entity =>
        {
            entity.ToTable("orders");

            entity.HasKey(o => o.Id);
            entity.Property(o => o.Id).HasColumnName("id");
            entity.Property(o => o.CustomerId).HasColumnName("customer_id").HasMaxLength(100).IsRequired();
            entity.Property(o => o.ShippingAddress).HasColumnName("shipping_address").HasMaxLength(500).IsRequired();
            entity.Property(o => o.Status)
                .HasColumnName("status")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(o => o.TotalAmount).HasColumnName("total_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(o => o.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            entity.Property(o => o.Version)
                .HasColumnName("version")
                .IsConcurrencyToken()
                .IsRequired();
            entity.Property(o => o.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(o => o.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasIndex(o => o.CustomerId).HasDatabaseName("ix_orders_customer_id");
            entity.HasIndex(o => o.Status).HasDatabaseName("ix_orders_status");
            entity.HasIndex(o => o.CreatedAt).HasDatabaseName("ix_orders_created_at");
            entity.HasIndex(o => new { o.Status, o.CreatedAt }).HasDatabaseName("ix_orders_status_created_at");
        });

        modelBuilder.Entity<OrderItem>(entity =>
        {
            entity.ToTable("order_items", t =>
            {
                t.HasCheckConstraint("ck_order_items_quantity_positive", "quantity > 0");
            });

            entity.HasKey(i => i.Id);
            entity.Property(i => i.Id).HasColumnName("id");
            entity.Property(i => i.OrderId).HasColumnName("order_id").IsRequired();
            entity.Property(i => i.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(i => i.ProductName).HasColumnName("product_name").HasMaxLength(200).IsRequired();
            entity.Property(i => i.Quantity).HasColumnName("quantity").IsRequired();
            entity.Property(i => i.UnitPrice).HasColumnName("unit_price").HasPrecision(18, 2).IsRequired();
            entity.Property(i => i.LineTotal).HasColumnName("line_total").HasPrecision(18, 2).IsRequired();

            entity.HasIndex(i => new { i.OrderId, i.ProductId })
                .IsUnique()
                .HasDatabaseName("ux_order_items_order_product");

            entity.HasOne(i => i.Order)
                .WithMany(o => o.Items)
                .HasForeignKey(i => i.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(i => i.Product)
                .WithMany()
                .HasForeignKey(i => i.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IdempotencyRecord>(entity =>
        {
            entity.ToTable("idempotency_records");

            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).HasColumnName("id");
            entity.Property(r => r.Key).HasColumnName("key").HasMaxLength(128).IsRequired();
            entity.Property(r => r.RequestHash).HasColumnName("request_hash").HasMaxLength(64).IsRequired();
            entity.Property(r => r.Status)
                .HasColumnName("status")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(r => r.OrderId).HasColumnName("order_id");
            entity.Property(r => r.ResponseStatusCode).HasColumnName("response_status_code");
            entity.Property(r => r.ResponseBody).HasColumnName("response_body");
            entity.Property(r => r.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(r => r.CompletedAt).HasColumnName("completed_at");

            entity.HasIndex(r => r.Key)
                .IsUnique()
                .HasDatabaseName("ux_idempotency_records_key");
        });
    }
}
