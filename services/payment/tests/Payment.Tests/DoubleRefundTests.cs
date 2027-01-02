using BuildingBlocks.Testing;
using Payment.Application.Payments.Commands;
using Payment.Infrastructure.Persistence;

namespace Payment.Tests;

/// <summary>Hai người cùng bấm hoàn một giao dịch: cổng chỉ được nhận một lệnh.</summary>
public sealed class DoubleRefundTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public DoubleRefundTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
        _host.Gateway().Reset();
    }

    [Theory]
    [InlineData(350_000)]
    [InlineData(100_000)]
    public async Task Nguoi_thu_hai_bam_khi_cong_chua_tra_loi_thi_khong_gui_lenh_thu_hai(decimal amount)
    {
        var (_, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        var release = _host.Gateway().HoldRefunds();
        var command = new RefundPaymentCommand(payment.Id, amount, "Giao thiếu");

        var first = Task.Run(() => _host.SendAsync(command));
        await Eventually.TrueAsync(() => Task.FromResult(_host.Gateway().Refunds.Count == 1), "lệnh đầu tới cổng");
        var second = Task.Run(() => _host.SendAsync(command));
        await Eventually.TrueAsync(() => Task.FromResult(second.IsCompleted || _host.Gateway().Refunds.Count == 2),
            "lệnh sau bị từ chối hoặc tới cổng");
        release();

        var secondError = await Record.ExceptionAsync(async () => DomainAssert.Succeeded(await second));
        DomainAssert.Succeeded(await first);
        Assert.NotNull(secondError);
        Assert.Single(_host.Gateway().Refunds);
    }
}
