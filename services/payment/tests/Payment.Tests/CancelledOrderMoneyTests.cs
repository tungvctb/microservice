using BuildingBlocks.Testing;
using Payment.Application.Payments.Commands;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Đơn đã hủy mà có tiền: tiền phải thành đúng một khoản cần hoàn, và không thu thêm nữa.</summary>
public sealed class CancelledOrderMoneyTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public CancelledOrderMoneyTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
        _host.Gateway().Reset();
    }

    [Fact]
    public async Task Huy_don_da_thanh_toan_thi_co_dung_mot_khoan_can_hoan()
    {
        var (order, _) = await _host.PlaceAsync();

        await _host.DeliverAsync(Cancel(order));

        var refund = Assert.Single((await _host.PaymentAsync(order.OrderId))!.Refunds);
        Assert.Equal(350_000m, refund.Amount.Amount);
        Assert.Contains("payment.refund_due", await _host.EventTypesAsync(order.OrderId));
        Assert.Empty(_host.Gateway().Refunds);
    }

    [Fact]
    public async Task Don_da_huy_thi_khong_thu_tien_nua()
    {
        var order = Order();
        await _host.DeliverAsync(Cancel(order));

        await _host.DeliverAsync(order);

        Assert.Empty(_host.Gateway().Charges);
        Assert.Null(await _host.PaymentAsync(order.OrderId));
    }

    [Fact]
    public async Task Tien_ve_dung_luc_don_bi_huy_thi_van_co_khoan_can_hoan()
    {
        var order = Order();
        // Việc hủy tới khi cổng đang thu: tiền về sau khi đơn đã hủy
        _host.Gateway().DuringCharge = () => _host.DeliverAsync(Cancel(order));

        await _host.DeliverAsync(order);

        var refund = Assert.Single((await _host.PaymentAsync(order.OrderId))!.Refunds);
        Assert.Equal(350_000m, refund.Amount.Amount);
    }

    [Fact]
    public async Task Don_cod_da_huy_thi_lenh_thu_tien_bi_tu_choi()
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        await _host.DeliverAsync(Cancel(order));
        _host.SignInAsStaff();

        var error = await Record.ExceptionAsync(async () =>
            DomainAssert.Succeeded(await _host.SendAsync(new CapturePaymentCommand(payment.Id))));

        Assert.NotNull(error);
        Assert.NotEqual(PaymentStatus.Captured, (await _host.PaymentAsync(order.OrderId))!.Status);
    }
}
