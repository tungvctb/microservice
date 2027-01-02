using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Order.Application.Common;
using Order.Application.Orders.Commands;
using Order.Application.Orders.Queries;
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

    private static PaymentSucceededIntegrationEvent Paid(OrderDto order) => new()
    {
        PaymentId = Guid.NewGuid(), OrderId = order.Id, CustomerId = order.CustomerId, Amount = 300_000m, TransactionRef = "TX-1"
    };

    private async Task<IEnumerable<string>> EventTypesAsync(Guid orderId) =>
        (await _host.OutboxForAsync(orderId)).Select(r => r.EventType);

    [Fact]
    public async Task Thanh_toan_xong_thi_xac_nhan_don_nhan_hai_lan_chi_xu_ly_mot_lan()
    {
        var order = await _host.PlaceOrderAsync();
        var paid = Paid(order);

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
        var first = Paid(order);

        await _host.DeliverAsync(first);
        await _host.DeliverAsync(Paid(order));   // mã khác nên inbox không chặn, aggregate tự chặn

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
    public async Task Tien_ve_cho_don_da_huy_thi_bo_qua_va_don_van_huy()
    {
        var order = await _host.PlaceOrderAsync();
        DomainAssert.Succeeded(await _host.SendAsync(new CancelOrderCommand(order.Id, "Khách đổi ý")));
        var paid = Paid(order);

        await _host.DeliverAsync(paid);

        // payment-service lo việc hoàn tiền, nên với order event này đã xử lý xong
        var saved = await _host.OrderAsync(order.Id);
        Assert.Equal((OrderStatus.Cancelled, null), (saved!.Status, saved.PaymentId));
        Assert.Single(await _host.InboxForAsync(paid.EventId));
        Assert.Empty(_host.Bus.MessagesFor(order.Id.ToString()));
        Assert.Contains(_host.Logs.Entries, e => e.Message.Contains(paid.PaymentId.ToString()));
    }

    /// <summary>
    /// Hai thao tác cùng đọc đơn rồi mới ghi, thao tác đầu ghi trước: giữ khóa dòng đơn tới khi cả hai cùng chờ.
    /// </summary>
    private async Task RunTogetherAsync(Guid orderId, Func<Task> first, Func<Task> second)
    {
        await using var holder = new NpgsqlConnection(_host.Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
                         "SELECT 1 FROM ordering.orders WHERE \"Id\" = @id FOR UPDATE", holder, transaction))
        {
            hold.Parameters.AddWithValue("id", orderId);
            await hold.ExecuteScalarAsync();
        }

        Task WaitingAsync(int count) => Eventually.TrueAsync(
            async () => await _host.Database.WaitingOnLockAsync() == count,
            $"{count} thao tác cùng chờ ghi dòng đơn", diagnostics: _host.Problems);

        var firstRun = Task.Run(first);
        await WaitingAsync(1);
        var secondRun = Task.Run(second);
        await WaitingAsync(2);

        await transaction.CommitAsync();
        await Task.WhenAll(firstRun, secondRun);
    }

    [Fact]
    public async Task Khach_huy_dung_luc_tien_ve_ma_tien_ghi_truoc_thi_lenh_huy_bi_chan()
    {
        var order = await _host.PlaceOrderAsync();
        var paid = Paid(order);

        await RunTogetherAsync(order.Id,
            () => _host.DeliverAsync(paid),
            () => Assert.ThrowsAsync<DbUpdateConcurrencyException>(
                () => _host.SendAsync(new CancelOrderCommand(order.Id, "Khách đổi ý"))));

        // Lệnh hủy đọc trạng thái cũ nên không được ghi đè, cũng không được phát order.cancelled
        var saved = await _host.OrderAsync(order.Id);
        Assert.Equal((OrderStatus.Confirmed, paid.PaymentId, null), (saved!.Status, saved.PaymentId, saved.CancellationReason));
        Assert.Equal(new[] { "order.placed", "order.confirmed" }, await EventTypesAsync(order.Id));
    }

    [Fact]
    public async Task Khach_huy_dung_luc_tien_ve_ma_lenh_huy_ghi_truoc_thi_don_van_huy_va_tien_khong_vao_DLQ()
    {
        var order = await _host.PlaceOrderAsync();
        var paid = Paid(order);

        await RunTogetherAsync(order.Id,
            async () => DomainAssert.Succeeded(await _host.SendAsync(new CancelOrderCommand(order.Id, "Khách đổi ý"))),
            () => _host.DeliverAsync(paid));

        // Consumer thử lại, đọc thấy đơn đã hủy: không xác nhận đơn, khoản cần hoàn do payment-service ghi
        var saved = await _host.OrderAsync(order.Id);
        Assert.Equal((OrderStatus.Cancelled, null), (saved!.Status, saved.PaymentId));
        Assert.Equal(new[] { "order.placed", "order.cancelled" }, await EventTypesAsync(order.Id));
        Assert.Single(await _host.InboxForAsync(paid.EventId));
        Assert.Empty(_host.Bus.MessagesFor(order.Id.ToString()));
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
    public async Task Khach_mo_don_cua_nguoi_khac_thi_bi_tu_choi_dung_cau()
    {
        var order = await _host.PlaceOrderAsync();
        _host.CurrentUser.Reset();   // khách khác

        var result = await _host.AskAsync(new GetOrderByIdQuery(order.Id));

        DomainAssert.Failed(result, "order.forbidden", ErrorType.Forbidden);
        Assert.Equal("Bạn không có quyền truy cập đơn hàng này.", result.Error.Message);
    }

    [Fact]
    public async Task Giao_hang_roi_hoan_tat_don_da_thanh_toan()
    {
        var order = await _host.PlaceOrderAsync();
        await _host.DeliverAsync(Paid(order));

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
