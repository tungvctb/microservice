using BuildingBlocks.Application.Messaging;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Inventory.Application.Common;
using Inventory.Application.EventHandlers;
using Inventory.Application.Reservations.Commands;
using Inventory.Application.Stocks.Commands;
using Inventory.Domain.Entities;
using Inventory.Domain.Enums;
using Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Inventory.Tests;

/// <summary>Đơn bị hủy: giữ chỗ chưa chốt thì nhả, đã chốt thì hàng về lại kho đúng một lần.</summary>
public sealed class CancelOrderStockTests : IClassFixture<InventoryFixture>
{
    private readonly ServiceTestHost<InventoryDbContext> _host;

    public CancelOrderStockTests(InventoryFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
    }

    private async Task<Guid> ReserveAsync(params (Guid ProductId, int Quantity)[] lines)
    {
        var orderId = Guid.NewGuid();
        var result = await _host.SendAsync(new ReserveStockCommand(orderId,
            lines.Select(l => new ReserveLineInput(l.ProductId, l.Quantity)).ToList()));

        DomainAssert.Succeeded(result);
        Assert.True(result.Value.Success, result.Value.Message);
        return orderId;
    }

    private static OrderCancelledIntegrationEvent Cancelled(Guid orderId, string reason = "Khách hủy") => new()
    {
        OrderId = orderId, OrderNumber = "ORD-TEST", CustomerId = Guid.NewGuid(), Reason = reason
    };

    [Fact]
    public async Task Huy_don_da_chot_thi_ton_thuc_ve_lai_nhu_truoc_khi_dat()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync((productId, 4));
        DomainAssert.Succeeded(await _host.SendAsync(new CommitReservationCommand(orderId)));

        await _host.DeliverAsync(Cancelled(orderId));

        var stock = await _host.StockAsync(productId);
        Assert.Equal((10, 0), (stock.QuantityOnHand, stock.QuantityReserved));
    }

    private async Task<Guid> CommittedAsync(params (Guid ProductId, int Quantity)[] lines)
    {
        var orderId = await ReserveAsync(lines);
        DomainAssert.Succeeded(await _host.SendAsync(new CommitReservationCommand(orderId)));
        return orderId;
    }

    private async Task<(int OnHand, int Reserved)> LevelsAsync(Guid productId)
    {
        var stock = await _host.StockAsync(productId);
        return (stock.QuantityOnHand, stock.QuantityReserved);
    }

    private async Task<ReservationStatus> StatusAsync(Guid orderId) =>
        (await _host.ReservationAsync(orderId))!.Status;

    /// <summary>Dòng lịch sử do hủy đơn: kiểu nhập, tham chiếu là mã đơn.</summary>
    private Task<List<StockMovement>> ReturnsAsync(Guid productId, Guid orderId) =>
        _host.WithDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.ProductId == productId && m.Type == StockMovementType.Inbound
                        && m.Reference == orderId.ToString())
            .ToListAsync());

    private bool InDeadLetter(IntegrationEvent @event) => _host.Bus.Messages.Any(m =>
        m.Topic.EndsWith(".dlq") && m.Payload.Contains(@event.EventId.ToString()));

    [Fact]
    public async Task Don_hai_dong_bi_huy_thi_tung_dong_duoc_cong_lai_va_co_lich_su()
    {
        var a = await _host.SeedStockAsync(10);
        var b = await _host.SeedStockAsync(5);
        await ReserveAsync((a, 3));                      // đơn khác đang giữ, không được đụng tới
        var orderId = await CommittedAsync((a, 2), (b, 1));

        await _host.DeliverAsync(Cancelled(orderId));

        Assert.Equal((10, 3), await LevelsAsync(a));
        Assert.Equal((5, 0), await LevelsAsync(b));
        Assert.Equal(ReservationStatus.Returned, await StatusAsync(orderId));

        var returnedA = Assert.Single(await ReturnsAsync(a, orderId));
        Assert.Equal((2, 10, "Hàng về kho do hủy đơn ORD-TEST"),
            (returnedA.Quantity, returnedA.QuantityAfter, returnedA.Note));
        var returnedB = Assert.Single(await ReturnsAsync(b, orderId));
        Assert.Equal((1, 5), (returnedB.Quantity, returnedB.QuantityAfter));

        // Không nhả chỗ nào nên không phát inventory.stock_released
        Assert.DoesNotContain(await _host.OutboxForAsync(orderId), r => r.EventType == "inventory.stock_released");
    }

    [Fact]
    public async Task Cong_lai_kho_thi_xoa_cache_ton()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await CommittedAsync((productId, 4));
        var cache = _host.Services.GetRequiredService<BuildingBlocks.Application.Caching.ICacheService>();
        await cache.SetAsync(CacheKeys.Stock(productId), "cũ");

        await _host.DeliverAsync(Cancelled(orderId));

        Assert.Null(await cache.GetAsync<string>(CacheKeys.Stock(productId)));
    }

    [Fact]
    public async Task Event_toi_hai_lan_hoac_hai_event_khac_ma_chi_cong_mot_lan()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await CommittedAsync((productId, 4));
        var first = Cancelled(orderId);
        var second = first with { EventId = Guid.NewGuid() };

        await _host.DeliverAsync(first);
        await _host.DeliverAsync(first);
        await _host.DeliverAsync(second);

        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Single(await ReturnsAsync(productId, orderId));
        Assert.Single(await _host.InboxForAsync(second.EventId));
    }

    [Fact]
    public async Task Hai_lan_chay_cung_luc_thi_version_cua_giu_cho_chan_lan_cong_thu_hai()
    {
        // Như khi khóa Redis hết hạn giữa chừng: cả hai cùng đọc thấy giữ chỗ đã chốt rồi mới ghi
        var productId = await _host.SeedStockAsync(10);
        var orderId = await CommittedAsync((productId, 4));
        _host.Locks.Behavior = LockBehavior.AlwaysGranted;

        await using var holder = new NpgsqlConnection(_host.Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
                         "SELECT 1 FROM inventory.reservations WHERE order_id = @id FOR UPDATE", holder, transaction))
        {
            hold.Parameters.AddWithValue("id", orderId);
            await hold.ExecuteScalarAsync();
        }

        var events = new[] { Cancelled(orderId), Cancelled(orderId) };
        var deliveries = events.Select(e => Task.Run(() => _host.DeliverAsync(e))).ToList();

        await Eventually.TrueAsync(async () => await _host.Database.WaitingOnLockAsync() == events.Length,
            "cả hai lượt cùng chờ ghi", diagnostics: _host.Problems);
        await transaction.CommitAsync();
        await Task.WhenAll(deliveries);

        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Single(await ReturnsAsync(productId, orderId));
        foreach (var e in events)
        {
            Assert.Single(await _host.InboxForAsync(e.EventId));
            Assert.False(InDeadLetter(e));
        }
    }

    [Fact]
    public async Task Huy_toi_truoc_tien_thi_nha_cho_va_khong_tru_kho()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync((productId, 4));
        var paid = new PaymentSucceededIntegrationEvent
        {
            PaymentId = Guid.NewGuid(), OrderId = orderId, CustomerId = Guid.NewGuid(), Amount = 1m, TransactionRef = "TX-1"
        };

        await _host.DeliverAsync(Cancelled(orderId));

        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Equal(ReservationStatus.Cancelled, await StatusAsync(orderId));
        Assert.Single(await _host.OutboxForAsync(orderId), r => r.EventType == "inventory.stock_released");

        await _host.DeliverAsync(paid);

        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Equal(ReservationStatus.Cancelled, await StatusAsync(orderId));
        Assert.Single(await _host.InboxForAsync(paid.EventId));
        Assert.False(InDeadLetter(paid));
        DomainAssert.Failed(await _host.SendAsync(new CommitReservationCommand(orderId)),
            "reservation.order_cancelled", ErrorType.Conflict);
    }

    [Fact]
    public async Task Chot_sau_khi_hang_da_ve_kho_bi_tu_choi()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await CommittedAsync((productId, 4));
        await _host.DeliverAsync(Cancelled(orderId));

        DomainAssert.Failed(await _host.SendAsync(new CommitReservationCommand(orderId)),
            "reservation.order_cancelled", ErrorType.Conflict);
        DomainAssert.Succeeded(await _host.SendAsync(new ReleaseReservationCommand(orderId, "Gọi tay")));

        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Equal(ReservationStatus.Returned, await StatusAsync(orderId));
    }

    [Theory]
    [InlineData(ReservationStatus.Released)]
    [InlineData(ReservationStatus.Expired)]
    public async Task Giu_cho_da_nha_hoac_het_han_bi_huy_thi_chi_doi_trang_thai(ReservationStatus before)
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync((productId, 4));
        await _host.WithDbAsync(async db =>
        {
            var reservation = await db.Reservations.SingleAsync(r => r.OrderId == orderId);
            if (before == ReservationStatus.Expired) reservation.MarkExpired();
            else reservation.Release("Nhả tay");
            (await db.StockItems.SingleAsync(s => s.ProductId == productId)).ReleaseReservation(4);
            await db.SaveChangesAsync();
            return true;
        });
        Assert.Equal(before, await StatusAsync(orderId));
        var released = (await _host.OutboxForAsync(orderId)).Count(r => r.EventType == "inventory.stock_released");

        await _host.DeliverAsync(Cancelled(orderId));

        Assert.Equal(ReservationStatus.Cancelled, await StatusAsync(orderId));
        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Empty(await ReturnsAsync(productId, orderId));
        Assert.Equal(released,
            (await _host.OutboxForAsync(orderId)).Count(r => r.EventType == "inventory.stock_released"));
    }

    [Fact]
    public async Task Khong_lay_duoc_khoa_thi_nem_loi_tam_thoi_va_event_con_chay_lai_duoc()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await CommittedAsync((productId, 4));
        var cancelled = Cancelled(orderId);
        _host.Locks.Behavior = LockBehavior.NeverGranted;

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var handler = scope.ServiceProvider.GetServices<IIntegrationEventHandler<OrderCancelledIntegrationEvent>>()
                .OfType<OrderCancelledHandler>().Single();
            await Assert.ThrowsAsync<RetryableEventException>(() => handler.HandleAsync(cancelled, default));
        }

        await _host.DeliverAsync(cancelled);

        Assert.Equal((6, 0), await LevelsAsync(productId));
        Assert.Empty(await _host.InboxForAsync(cancelled.EventId));
        Assert.True(InDeadLetter(cancelled));

        _host.Locks.Behavior = LockBehavior.Exclusive;
        await _host.DeliverAsync(cancelled);

        Assert.Equal((10, 0), await LevelsAsync(productId));
    }

    [Fact]
    public async Task Khoa_ban_o_lan_dau_thi_event_duoc_thu_lai_va_xu_ly_xong()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await CommittedAsync((productId, 4));
        var cancelled = Cancelled(orderId);
        var held = await _host.Locks.AcquireAsync(CacheKeys.StockLock(productId),
            TimeSpan.FromSeconds(30), TimeSpan.Zero);

        var delivery = _host.DeliverAsync(cancelled);
        await Task.Delay(TimeSpan.FromSeconds(6));      // quá 5 giây chờ khóa của lần thử đầu
        Assert.False(delivery.IsCompleted);
        await held!.DisposeAsync();
        await delivery;

        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Single(await _host.InboxForAsync(cancelled.EventId));
        Assert.False(InDeadLetter(cancelled));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ly_do_huy_dai_300_ky_tu_van_luu_duoc(bool committed)
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = committed
            ? await CommittedAsync((productId, 4))
            : await ReserveAsync((productId, 4));
        var reason = new string('a', 300);
        var cancelled = Cancelled(orderId, reason);

        await _host.DeliverAsync(cancelled);

        Assert.Equal((10, 0), await LevelsAsync(productId));
        Assert.Equal(reason, (await _host.ReservationAsync(orderId))!.Note);
        Assert.Single(await _host.InboxForAsync(cancelled.EventId));
    }

    [Fact]
    public async Task Thieu_mot_dong_ton_thi_khong_cong_dong_nao_va_chay_lai_duoc()
    {
        var a = await _host.SeedStockAsync(10);
        var b = await _host.SeedStockAsync(5);
        var orderId = await CommittedAsync((a, 2), (b, 1));
        await _host.WithDbAsync(db => db.StockItems.Where(s => s.ProductId == b).ExecuteDeleteAsync());
        var cancelled = Cancelled(orderId);

        await _host.DeliverAsync(cancelled);

        Assert.Equal((8, 0), await LevelsAsync(a));
        Assert.Empty(await ReturnsAsync(a, orderId));
        Assert.Equal(ReservationStatus.Committed, await StatusAsync(orderId));
        Assert.Empty(await _host.InboxForAsync(cancelled.EventId));
        Assert.True(InDeadLetter(cancelled));

        DomainAssert.Succeeded(await _host.SendAsync(new CreateStockItemCommand(b, $"SKU2-{b:N}", 4, 0)));
        await _host.DeliverAsync(cancelled);
        await _host.DeliverAsync(cancelled);

        Assert.Equal((10, 0), await LevelsAsync(a));
        Assert.Equal((5, 0), await LevelsAsync(b));
        Assert.Equal(ReservationStatus.Returned, await StatusAsync(orderId));
    }
}
