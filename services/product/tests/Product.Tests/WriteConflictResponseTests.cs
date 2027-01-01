using System.Text.Json;
using BuildingBlocks.Infrastructure.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Product.Domain.Entities;
using Product.Infrastructure.Persistence;

namespace Product.Tests;

/// <summary>
/// Lỗi ghi thật của EF trên PostgreSQL đi qua ExceptionHandlingMiddleware ra mã HTTP nào.
/// Gọi thẳng middleware, không qua service đang chạy.
/// </summary>
public sealed class WriteConflictResponseTests(ProductFixture fixture) : IClassFixture<ProductFixture>
{
    private static async Task<(int Status, string? Code, string? Message)> ResponseForAsync(Exception error)
    {
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;

        await new ExceptionHandlingMiddleware(_ => throw error, NullLogger<ExceptionHandlingMiddleware>.Instance)
            .InvokeAsync(context);

        using var json = JsonDocument.Parse(body.ToArray());
        var detail = json.RootElement.GetProperty("error");
        return (context.Response.StatusCode, detail.GetProperty("code").GetString(),
            detail.GetProperty("message").GetString());
    }

    private async Task<Guid> SaveCategoryAsync()
    {
        var category = Category.Create($"Danh muc {Guid.NewGuid():N}");
        await fixture.Host.WithDbAsync(async db =>
        {
            db.Categories.Add(category);
            await db.SaveChangesAsync();
        });
        return category.Id;
    }

    private static ProductItem NewProduct(Guid categoryId, string sku) =>
        ProductItem.Create(sku, "Bàn phím", null, 100_000m, "VND", categoryId, null);

    [Fact]
    public async Task Hai_phien_cung_sua_mot_san_pham_thi_phien_luu_sau_nhan_409()
    {
        var categoryId = await SaveCategoryAsync();
        var product = NewProduct(categoryId, $"P-{Guid.NewGuid():N}");
        await fixture.Host.WithDbAsync(async db =>
        {
            db.Products.Add(product);
            await db.SaveChangesAsync();
        });

        await using var firstScope = fixture.Host.Services.CreateAsyncScope();
        await using var secondScope = fixture.Host.Services.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var second = secondScope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var seenByFirst = await first.Products.SingleAsync(p => p.Id == product.Id);
        var seenBySecond = await second.Products.SingleAsync(p => p.Id == product.Id);

        seenByFirst.UpdateDetails("Tên của phiên một", null, categoryId, null);
        await first.SaveChangesAsync();
        seenBySecond.UpdateDetails("Tên của phiên hai", null, categoryId, null);
        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());

        Assert.Equal((409, "concurrency.conflict",
                "Dữ liệu vừa được người khác thay đổi. Vui lòng tải lại rồi thử lại."),
            await ResponseForAsync(error));
    }

    [Fact]
    public async Task Ghi_trung_sku_thi_nhan_409_va_khong_lo_ten_bang_hay_chi_muc()
    {
        var categoryId = await SaveCategoryAsync();
        var sku = $"P-{Guid.NewGuid():N}";

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => fixture.Host.WithDbAsync(async db =>
        {
            db.Products.AddRange(NewProduct(categoryId, sku), NewProduct(categoryId, sku));
            await db.SaveChangesAsync();
        }));

        Assert.Equal((409, "db.duplicate", "Dữ liệu đã tồn tại."), await ResponseForAsync(error));
    }

    [Fact]
    public async Task Loi_ghi_vi_ly_do_khac_van_la_500()
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => fixture.Host.WithDbAsync(async db =>
        {
            db.Categories.Add(Category.Create(new string('a', 121)));
            await db.SaveChangesAsync();
        }));

        var response = await ResponseForAsync(error);

        Assert.Equal((500, "server.error"), (response.Status, response.Code));
    }
}
