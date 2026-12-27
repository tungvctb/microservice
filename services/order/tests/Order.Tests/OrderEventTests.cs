using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Order.Application.Orders.Commands;
using Order.Domain.Enums;
using Order.Infrastructure.Persistence;

namespace Order.Tests;

/// <summary>
/// Sau khi đặt: kết quả thanh toán đi qua bước xử lý thật của KafkaConsumerService (inbox, handler, DLQ),
/// và lệnh hủy đơn của người dùng. PostgreSQL thật.
/// </summary>
public sealed class OrderEventTests : IClassFixture<OrderFixture>
{
    private readonly ServiceTestHost<OrderDbContext> _host;

    public OrderEventTests(OrderFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
    }

    private static PaymentSucceededIntegrationEvent Paid(Guid orderId) => new()
    {
        PaymentId = Guid.NewGuid(), OrderId = orderId, CustomerId = Guid.NewGuid(), Amount = 300_000m, TransactionRef = "TX-1"
    };

    private async Task<IEnumerable<string>> EventTypesAsync(Guid orderId) =>
        (await _host.OutboxForAsync(orderId)).Select(r => r.EventType);

    [Fact]
    public async Task Thanh_toan_xong_thi_xac_nhan_don_nhan_hai_lan_chi_xu_ly_mot_lan()
    {
        var order = await _host.PlaceOrderAsync();
        var paid = Paid(order.Id);

        await _host.DeliverAsync(paid);
        await _host.DeliverAsync(paid);   // Kafka giao lại

        var saved = await _host.OrderAsync(order.Id);
        Assert.Equal((OrderStatus.Confirmed, paid.PaymentId, "TX-1"), (saved!.Status, saved.PaymentId, saved.PaymentRef));
        Assert.Equal(new[] { "order.placed", "order.confirmed" }, await EventTypesAsync(order.Id));
        Assert.Equal(1, _host.Handled.Count(paid.EventId));
        Assert.Equal(1, _host.Inbox.DuplicatesSkipped(paid.EventId));
        Assert.Single(await _host.InboxForAsync(paid.EventId));
    }

    [Fact]
    public async Task Hai_event_thanh_toan_khac_ma_cho_cung_don_chi_xac_nhan_mot_lan()
    {
        var order = await _host.PlaceOrderAsync();
        var first = Paid(order.Id);

        await _host.DeliverAsync(first);
        await _host.DeliverAsync(Paid(order.Id));   // mã khác nên inbox không chặn, aggregate tự chặn

        Assert.Equal(first.PaymentId, (await _host.OrderAsync(order.Id))!.PaymentId);
        Assert.Equal(new[] { "order.placed", "order.confirmed" }, await EventTypesAsync(order.Id));
    }

    [Fact]
    public async Task Thanh_toan_hong_thi_huy_don_va_phat_order_cancelled_kem_ma_giu_cho()
    {
        var order = await _host.PlaceOrderAsync();
        var failed = new PaymentFailedIntegrationEvent
        {
            PaymentId = Guid.NewGuid(), OrderId = order.Id, CustomerId = order.CustomerId, Reason = "Thẻ bị từ chối"
        };
        _host.CurrentUser.SignOut();   // consumer Kafka không có người dùng nào đăng nhập

        await _host.DeliverAsync(failed);
        await _host.DeliverAsync(failed);

        var saved = await _host.OrderAsync(order.Id);
        Assert.Equal((OrderStatus.Cancelled, "Thanh toán thất bại: Thẻ bị từ chối"), (saved!.Status, saved.CancellationReason));
        Assert.Equal(1, _host.Handled.Count(failed.EventId));

        var rows = await _host.OutboxForAsync(order.Id);
        Assert.Equal(new[] { "order.placed", "order.cancelled" }, rows.Select(r => r.EventType));
        Assert.Equal(order.ReservationId, rows[1].ReadAs<OrderCancelledIntegrationEvent>().ReservationId);
    }

    [Fact]
    public async Task Tien_ve_cho_don_da_huy_thi_vao_DLQ_cho_nguoi_xu_ly_va_don_van_huy()
    {
        var order = await _host.PlaceOrderAsync();
        DomainAssert.Succeeded(await _host.SendAsync(new CancelOrderCommand(order.Id, "Khách đổi ý")));
        var paid = Paid(order.Id);

        await _host.DeliverAsync(paid);

        Assert.Equal(OrderStatus.Cancelled, (await _host.OrderAsync(order.Id))!.Status);
        Assert.Empty(await _host.InboxForAsync(paid.EventId));
        var dead = Assert.Single(_host.Bus.MessagesFor(order.Id.ToString()));
        Assert.Equal(KafkaTopics.DeadLetterFor(KafkaTopics.PaymentEvents), dead.Topic);
    }

    [Fact]
    public async Task Chi_chu_don_hoac_nhan_vien_huy_duoc_don()
    {
        var order = await _host.PlaceOrderAsync();

        _host.CurrentUser.Reset();   // khách khác
        DomainAssert.Failed(await _host.SendAsync(new CancelOrderCommand(order.Id, "Phá")),
            "order.forbidden", ErrorType.Forbidden);
        Assert.Equal(OrderStatus.AwaitingPayment, (await _host.OrderAsync(order.Id))!.Status);

        _host.CurrentUser.Roles = new[] { "Manager" };
        DomainAssert.Succeeded(await _host.SendAsync(new CancelOrderCommand(order.Id, "Khách gọi điện")));
        Assert.Equal(OrderStatus.Cancelled, (await _host.OrderAsync(order.Id))!.Status);
    }

    [Fact]
    public async Task Giao_hang_roi_hoan_tat_don_da_thanh_toan()
    {
        var order = await _host.PlaceOrderAsync();
        await _host.DeliverAsync(Paid(order.Id));

        DomainAssert.Succeeded(await _host.SendAsync(new ShipOrderCommand(order.Id)));
        DomainAssert.Succeeded(await _host.SendAsync(new CompleteOrderCommand(order.Id)));

        Assert.Equal(OrderStatus.Completed, (await _host.OrderAsync(order.Id))!.Status);
        Assert.Equal(new[] { "order.placed", "order.confirmed", "order.completed" }, await EventTypesAsync(order.Id));
    }

    [Fact]
    public async Task Thao_tac_tren_don_khong_ton_tai_thi_bao_khong_tim_thay()
    {
        var id = Guid.NewGuid();

        DomainAssert.Failed(await _host.SendAsync(new CancelOrderCommand(id, "x")), "order.not_found", ErrorType.NotFound);
        DomainAssert.Failed(await _host.SendAsync(new ShipOrderCommand(id)), "order.not_found", ErrorType.NotFound);
        DomainAssert.Failed(await _host.SendAsync(new CompleteOrderCommand(id)), "order.not_found", ErrorType.NotFound);
    }
}
