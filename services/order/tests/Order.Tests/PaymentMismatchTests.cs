using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Testing;
using Microsoft.Extensions.Logging;
using Order.Application.Common;
using Order.Domain.Enums;
using Order.Infrastructure.Persistence;

namespace Order.Tests;

/// <summary>Đơn chỉ thành đã trả khi số tiền, loại tiền và khách của giao dịch khớp với đơn.</summary>
public sealed class PaymentMismatchTests : IClassFixture<OrderFixture>
{
    private readonly ServiceTestHost<OrderDbContext> _host;

    public PaymentMismatchTests(OrderFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
    }

    private static PaymentSucceededIntegrationEvent Paid(OrderDto order, decimal amount = 300_000m,
        string currency = "VND", Guid? customerId = null) => new()
    {
        PaymentId = Guid.NewGuid(), OrderId = order.Id, CustomerId = customerId ?? order.CustomerId,
        Amount = amount, Currency = currency, TransactionRef = "TX-1"
    };

    private IEnumerable<CapturedLog> ErrorsAbout(PaymentSucceededIntegrationEvent paid) =>
        _host.Logs.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains(paid.PaymentId.ToString()));

    private async Task AssertNotConfirmedAsync(OrderDto order, PaymentSucceededIntegrationEvent paid)
    {
        var saved = await _host.OrderAsync(order.Id);
        Assert.Equal((OrderStatus.AwaitingPayment, null), (saved!.Status, saved.PaymentId));
        Assert.Equal(new[] { "order.placed" }, (await _host.OutboxForAsync(order.Id)).Select(r => r.EventType));
        // Đã xử lý xong: có trong inbox, không vào DLQ
        Assert.Single(await _host.InboxForAsync(paid.EventId));
        Assert.Empty(_host.Bus.MessagesFor(order.Id.ToString()));
        Assert.Single(ErrorsAbout(paid));
    }

    [Theory]
    [InlineData(299_999, "VND")]
    [InlineData(300_001, "VND")]
    [InlineData(300_000, "USD")]
    public async Task So_tien_hoac_loai_tien_lech_thi_don_van_cho_thanh_toan(int amount, string currency)
    {
        var order = await _host.PlaceOrderAsync();
        var paid = Paid(order, amount, currency);

        await _host.DeliverAsync(paid);

        await AssertNotConfirmedAsync(order, paid);
        var message = ErrorsAbout(paid).Single().Message;
        Assert.Contains(order.Id.ToString(), message);
        Assert.Contains(currency, message);
    }

    [Fact]
    public async Task Dung_so_tien_nhung_khac_khach_thi_khong_xac_nhan_va_log_co_ca_hai_ma_khach()
    {
        var order = await _host.PlaceOrderAsync();
        var other = Guid.NewGuid();
        var paid = Paid(order, customerId: other);

        await _host.DeliverAsync(paid);

        await AssertNotConfirmedAsync(order, paid);
        var message = ErrorsAbout(paid).Single().Message;
        Assert.Contains(order.CustomerId.ToString(), message);
        Assert.Contains(other.ToString(), message);
    }

    [Fact]
    public async Task Dung_so_tien_va_dung_khach_thi_xac_nhan_ke_ca_loai_tien_viet_thuong()
    {
        var order = await _host.PlaceOrderAsync();

        await _host.DeliverAsync(Paid(order, 300_000.00m, "vnd"));

        Assert.Equal(OrderStatus.Confirmed, (await _host.OrderAsync(order.Id))!.Status);
    }

    [Fact]
    public async Task Don_da_xac_nhan_thi_event_lech_den_sau_duoc_bo_qua_khong_bao_loi()
    {
        var order = await _host.PlaceOrderAsync();
        await _host.DeliverAsync(Paid(order));
        var late = Paid(order, 1m);

        await _host.DeliverAsync(late);

        Assert.Equal(OrderStatus.Confirmed, (await _host.OrderAsync(order.Id))!.Status);
        Assert.Empty(ErrorsAbout(late));
        Assert.Single(await _host.InboxForAsync(late.EventId));
    }
}
