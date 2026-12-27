using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Inventory.Application.Reservations.Commands;
using Inventory.Application.Stocks.Queries;
using Inventory.Domain.Enums;
using Inventory.Domain.Repositories;
using Inventory.Infrastructure.BackgroundJobs;
using Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Inventory.Tests;

/// <summary>Sau khi giữ chỗ: chốt (trừ kho thật), nhả (bồi hoàn) và hết hạn. PostgreSQL thật.</summary>
public sealed class ReservationLifecycleTests : IClassFixture<InventoryFixture>
{
    private readonly ServiceTestHost<InventoryDbContext> _host;

    public ReservationLifecycleTests(InventoryFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
    }

    private async Task<Guid> ReserveAsync(Guid productId, int quantity, int ttlSeconds = 900)
    {
        var orderId = Guid.NewGuid();
        var result = await _host.SendAsync(new ReserveStockCommand(orderId,
            new[] { new ReserveLineInput(productId, quantity) }, ttlSeconds));

        DomainAssert.Succeeded(result);
        Assert.True(result.Value.Success, result.Value.Message);
        return orderId;
    }

    private Task<int> MovementsAsync(Guid productId, StockMovementType type) =>
        _host.WithDbAsync(db => db.StockMovements.CountAsync(m => m.ProductId == productId && m.Type == type));

    [Fact]
    public async Task Chot_giu_cho_tru_kho_that_va_goi_lai_khong_tru_them()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync(productId, 4);

        DomainAssert.Succeeded(await _host.SendAsync(new CommitReservationCommand(orderId)));
        DomainAssert.Succeeded(await _host.SendAsync(new CommitReservationCommand(orderId)));

        var stock = await _host.StockAsync(productId);
        Assert.Equal((6, 0, 6), (stock.QuantityOnHand, stock.QuantityReserved, stock.QuantityAvailable));
        Assert.Equal(ReservationStatus.Committed, (await _host.ReservationAsync(orderId))!.Status);

        var outbound = await _host.WithDbAsync(db => db.StockMovements.AsNoTracking()
            .SingleAsync(m => m.ProductId == productId && m.Type == StockMovementType.Outbound));
        Assert.Equal((4, 6, orderId.ToString()), (outbound.Quantity, outbound.QuantityAfter, outbound.Reference));
    }

    [Fact]
    public async Task Nha_giu_cho_tra_hang_ve_ban_duoc_va_goi_lai_khong_tra_them()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync(productId, 4);

        DomainAssert.Succeeded(await _host.SendAsync(new ReleaseReservationCommand(orderId, "Thanh toán thất bại")));
        DomainAssert.Succeeded(await _host.SendAsync(new ReleaseReservationCommand(orderId, "Gọi lại")));

        var stock = await _host.StockAsync(productId);
        Assert.Equal((10, 0, 10), (stock.QuantityOnHand, stock.QuantityReserved, stock.QuantityAvailable));

        var reservation = await _host.ReservationAsync(orderId);
        Assert.Equal(ReservationStatus.Released, reservation!.Status);
        Assert.Equal("Thanh toán thất bại", reservation.Note);
        Assert.Equal(1, await MovementsAsync(productId, StockMovementType.Released));

        // Outbox của đơn: một dòng lúc giữ, một dòng lúc nhả
        var rows = await _host.OutboxForAsync(orderId);
        Assert.Equal(new[] { "inventory.stock_reserved", "inventory.stock_released" }, rows.Select(r => r.EventType));
        Assert.Equal(reservation.Id, rows[1].ReadAs<StockReleasedIntegrationEvent>().ReservationId);
    }

    [Fact]
    public async Task Chot_hoac_nha_don_chua_tung_giu_cho_thi_bao_khong_tim_thay()
    {
        var orderId = Guid.NewGuid();

        DomainAssert.Failed(await _host.SendAsync(new CommitReservationCommand(orderId)),
            "reservation.not_found", ErrorType.NotFound);
        DomainAssert.Failed(await _host.SendAsync(new ReleaseReservationCommand(orderId)),
            "reservation.not_found", ErrorType.NotFound);
    }

    [Fact]
    public async Task Nha_sau_khi_da_chot_khong_tra_hang_lai()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync(productId, 4);
        await _host.SendAsync(new CommitReservationCommand(orderId));

        DomainAssert.Succeeded(await _host.SendAsync(new ReleaseReservationCommand(orderId, "Muộn")));

        var stock = await _host.StockAsync(productId);
        Assert.Equal((6, 0), (stock.QuantityOnHand, stock.QuantityReserved));
        Assert.Equal(ReservationStatus.Committed, (await _host.ReservationAsync(orderId))!.Status);
    }

    [Fact]
    public async Task Chot_giu_cho_da_nha_bi_tu_choi_va_khong_an_vao_phan_giu_cua_don_khac()
    {
        var productId = await _host.SeedStockAsync(10);
        var released = await ReserveAsync(productId, 3);
        await _host.SendAsync(new ReleaseReservationCommand(released, "Khách hủy"));
        var other = await ReserveAsync(productId, 3);

        // Tiền về sau khi hàng đã nhả: phải báo lỗi để người xử lý, không được lấy 3 món đơn khác đang giữ
        await Assert.ThrowsAnyAsync<BuildingBlocks.Core.Exceptions.DomainException>(
            () => _host.SendAsync(new CommitReservationCommand(released)));

        var stock = await _host.StockAsync(productId);
        Assert.Equal((10, 3), (stock.QuantityOnHand, stock.QuantityReserved));
        Assert.Equal(ReservationStatus.Released, (await _host.ReservationAsync(released))!.Status);
        Assert.Equal(ReservationStatus.Pending, (await _host.ReservationAsync(other))!.Status);
        Assert.Equal(0, await MovementsAsync(productId, StockMovementType.Outbound));
    }

    /// <summary>Các đơn mà job sẽ thấy là quá hạn. Giới hạn đủ lớn để đơn của test khác trong lớp không che mất.</summary>
    private async Task<IReadOnlyList<Guid>> ExpiredOrdersAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var expired = await scope.ServiceProvider.GetRequiredService<IReservationRepository>().GetExpiredAsync(1000);
        return expired.Select(r => r.OrderId).ToList();
    }

    [Fact]
    public async Task Het_han_giu_cho_thi_job_nen_tu_nha_hang_con_han_thi_khong_dung()
    {
        var productId = await _host.SeedStockAsync(10);
        var expiring = await ReserveAsync(productId, 4, ttlSeconds: 1);
        var stillValid = await ReserveAsync(productId, 2, ttlSeconds: 900);
        Assert.Equal(6, (await _host.StockAsync(productId)).QuantityReserved);

        await Task.Delay(1500);   // quá hạn 1 giây của đơn đầu

        // Hỏi thẳng danh sách job sẽ nhả: chỉ nhìn đơn còn hạn sau khi job chạy thì có lúc job chưa kịp đụng tới nó
        var expired = await ExpiredOrdersAsync();
        Assert.Contains(expiring, expired);
        Assert.DoesNotContain(stillValid, expired);

        await using (await _host.StartBackgroundAsync<ReservationExpiryJob>())
        {
            await Eventually.TrueAsync(
                async () => (await _host.ReservationAsync(expiring))!.Status != ReservationStatus.Pending,
                "job nhả giữ chỗ quá hạn", diagnostics: _host.Problems);
        }

        var reservation = await _host.ReservationAsync(expiring);
        Assert.Contains(reservation!.Status, new[] { ReservationStatus.Released, ReservationStatus.Expired });
        Assert.Equal("Hết hạn giữ chỗ", reservation.Note);
        Assert.Equal(ReservationStatus.Pending, (await _host.ReservationAsync(stillValid))!.Status);

        var stock = await _host.StockAsync(productId);
        Assert.Equal((10, 2, 8), (stock.QuantityOnHand, stock.QuantityReserved, stock.QuantityAvailable));

        Assert.Contains(await _host.OutboxForAsync(expiring), r => r.EventType == "inventory.stock_released");
        Assert.DoesNotContain(await _host.OutboxForAsync(stillValid), r => r.EventType == "inventory.stock_released");
        Assert.DoesNotContain(expiring, await ExpiredOrdersAsync());   // nhả rồi thì vòng sau không lấy lại
    }

    [Fact]
    public async Task Doc_ton_kho_qua_cache_va_cache_bi_xoa_khi_ton_doi()
    {
        var productId = await _host.SeedStockAsync(10);

        var first = await _host.AskAsync(new GetStockByProductQuery(productId));
        Assert.Equal(10, first.Value.QuantityAvailable);
        Assert.Contains(_host.Cache.Keys, k => k.Contains(productId.ToString()));

        await ReserveAsync(productId, 4);

        // Giữ chỗ xong phải xóa cache, nếu không khách vẫn thấy còn 10
        var second = await _host.AskAsync(new GetStockByProductQuery(productId));
        Assert.Equal(6, second.Value.QuantityAvailable);
    }

    [Fact]
    public async Task Chot_va_nha_giu_cho_cung_xoa_cache_ton()
    {
        var productId = await _host.SeedStockAsync(10);
        var committed = await ReserveAsync(productId, 4);
        var released = await ReserveAsync(productId, 3);

        async Task<(int OnHand, int Available)> ReadThroughCacheAsync()
        {
            var stock = (await _host.AskAsync(new GetStockByProductQuery(productId))).Value;
            Assert.Contains(_host.Cache.Keys, k => k.Contains(productId.ToString()));
            return (stock.QuantityOnHand, stock.QuantityAvailable);
        }

        Assert.Equal((10, 3), await ReadThroughCacheAsync());

        DomainAssert.Succeeded(await _host.SendAsync(new CommitReservationCommand(committed)));
        Assert.Equal((6, 3), await ReadThroughCacheAsync());

        DomainAssert.Succeeded(await _host.SendAsync(new ReleaseReservationCommand(released, "Khách hủy")));
        Assert.Equal((6, 6), await ReadThroughCacheAsync());
    }
}
