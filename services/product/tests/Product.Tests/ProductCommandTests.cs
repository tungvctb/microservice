using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Product.Application;
using Product.Application.Categories.Commands;
using Product.Application.Products.Commands;
using Product.Application.Products.Queries;
using Product.Infrastructure;
using Product.Infrastructure.Persistence;

namespace Product.Tests;

/// <summary>Một host và một database riêng cho lớp test. Phần đăng ký giữ khớp với Product.Api/Program.cs.</summary>
public sealed class ProductFixture : IAsyncLifetime
{
    public ServiceTestHost<ProductDbContext> Host { get; private set; } = null!;

    public async Task InitializeAsync() =>
        Host = await ServiceTestHost<ProductDbContext>.StartAsync("product", (builder, consumerGroup) =>
        {
            builder
                .AddKafkaMessaging(consumerGroup, Array.Empty<string>(), typeof(Product.Application.DependencyInjection).Assembly)
                .AddProductInfrastructure()
                .AddOutboxProcessing<ProductDbContext>();

            builder.Services.AddProductApplication();
        });

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();   // null khi InitializeAsync đã lỗi
    }
}

/// <summary>Command của Catalog trên PostgreSQL thật: dữ liệu, dòng outbox và cache.</summary>
public sealed class ProductCommandTests : IClassFixture<ProductFixture>
{
    private readonly ServiceTestHost<ProductDbContext> _host;

    public ProductCommandTests(ProductFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
    }

    private async Task<Guid> CategoryAsync()
    {
        var result = await _host.SendAsync(new CreateCategoryCommand($"Danh muc {Guid.NewGuid():N}", null));
        DomainAssert.Succeeded(result);
        return result.Value.Id;
    }

    private static CreateProductCommand NewProduct(Guid categoryId, string? sku = null) =>
        new(sku ?? $"P-{Guid.NewGuid():N}", "Bàn phím", null, 100_000m, "VND", categoryId, null, 7);

    private async Task<Guid> ProductAsync()
    {
        var result = await _host.SendAsync(NewProduct(await CategoryAsync()));
        DomainAssert.Succeeded(result);
        return result.Value.Id;
    }

    [Fact]
    public async Task Tao_san_pham_luu_va_ghi_outbox_product_created()
    {
        var id = await ProductAsync();

        var row = Assert.Single(await _host.OutboxForAsync(id));
        Assert.Equal(("product.created", KafkaTopics.ProductEvents), (row.EventType, row.Topic));
        var created = row.ReadAs<ProductCreatedIntegrationEvent>();
        Assert.Equal((id, 100_000m, "VND", 7), (created.ProductId, created.Price, created.Currency, created.InitialStock));
    }

    [Fact]
    public async Task Trung_sku_khong_phan_biet_hoa_thuong_bi_tu_choi()
    {
        var categoryId = await CategoryAsync();
        var sku = $"trung-{Guid.NewGuid():N}";
        DomainAssert.Succeeded(await _host.SendAsync(NewProduct(categoryId, sku)));

        var again = await _host.SendAsync(NewProduct(categoryId, sku.ToUpperInvariant()));

        DomainAssert.Failed(again, "product.sku_duplicated", ErrorType.Conflict);
        Assert.Equal(1, await _host.WithDbAsync(db => db.Products.CountAsync(p => p.CategoryId == categoryId)));
    }

    [Fact]
    public async Task Danh_muc_khong_co_hoac_da_ngung_thi_khong_tao_duoc_san_pham()
    {
        var inactive = await CategoryAsync();
        DomainAssert.Succeeded(await _host.SendAsync(
            new UpdateCategoryCommand(inactive, $"Ngung {inactive:N}", null, IsActive: false)));

        DomainAssert.Failed(await _host.SendAsync(NewProduct(Guid.NewGuid())), "product.invalid_category", ErrorType.Validation);
        DomainAssert.Failed(await _host.SendAsync(NewProduct(inactive)), "product.invalid_category", ErrorType.Validation);
    }

    [Fact]
    public async Task Doi_gia_ghi_outbox_va_xoa_cache_san_pham()
    {
        var id = await ProductAsync();
        Assert.Equal(100_000m, (await _host.AskAsync(new GetProductByIdQuery(id))).Value.Price);   // vào cache

        DomainAssert.Succeeded(await _host.SendAsync(new ChangeProductPriceCommand(id, 90_000m, "VND")));

        Assert.Equal(90_000m, (await _host.AskAsync(new GetProductByIdQuery(id))).Value.Price);
        var changed = (await _host.OutboxForAsync(id))[^1].ReadAs<ProductPriceChangedIntegrationEvent>();
        Assert.Equal((100_000m, 90_000m), (changed.OldPrice, changed.NewPrice));
    }

    [Fact]
    public async Task Sua_thong_tin_ghi_outbox_product_updated()
    {
        var id = await ProductAsync();

        var updated = await _host.SendAsync(new UpdateProductCommand(id, "Bàn phím cơ", null, await CategoryAsync(), null));
        DomainAssert.Succeeded(updated);

        var rows = await _host.OutboxForAsync(id);
        Assert.Equal(new[] { "product.created", "product.updated" }, rows.Select(r => r.EventType));
        Assert.Equal(KafkaTopics.ProductEvents, rows[1].Topic);
        var @event = rows[1].ReadAs<ProductUpdatedIntegrationEvent>();
        Assert.Equal((id, updated.Value.Sku, "Bàn phím cơ", true), (@event.ProductId, @event.Sku, @event.Name, @event.IsActive));
    }

    [Fact]
    public async Task Xoa_san_pham_van_phat_product_deleted_trong_cung_lan_luu()
    {
        var id = await ProductAsync();

        DomainAssert.Succeeded(await _host.SendAsync(new DeleteProductCommand(id)));

        Assert.Equal(0, await _host.WithDbAsync(db => db.Products.CountAsync(p => p.Id == id)));
        Assert.Equal(new[] { "product.created", "product.deleted" },
            (await _host.OutboxForAsync(id)).Select(r => r.EventType));
        DomainAssert.Failed(await _host.SendAsync(new DeleteProductCommand(id)), "product.not_found", ErrorType.NotFound);
    }

    [Fact]
    public async Task Danh_muc_con_san_pham_thi_khong_xoa_duoc()
    {
        var categoryId = await CategoryAsync();
        var product = await _host.SendAsync(NewProduct(categoryId));

        DomainAssert.Failed(await _host.SendAsync(new DeleteCategoryCommand(categoryId)),
            "category.has_products", ErrorType.Conflict);

        await _host.SendAsync(new DeleteProductCommand(product.Value.Id));
        DomainAssert.Succeeded(await _host.SendAsync(new DeleteCategoryCommand(categoryId)));
    }
}
