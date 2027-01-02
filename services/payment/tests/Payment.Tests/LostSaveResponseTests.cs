using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>
/// Kết quả của cổng đã lưu xong nhưng phản hồi của DB bị mất: lần làm lại thấy khoản đã có kết quả,
/// phải trả lời theo đúng kết quả đó.
/// </summary>
public sealed class LostSaveResponseTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public LostSaveResponseTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetAll();
    }

    /// <summary>Móc đặt lúc đang gọi cổng, nên trúng lần lưu kết quả chứ không phải lần lưu "đang hoàn".</summary>
    private void LoseResultSaveResponse(Func<Task>? meanwhile = null) => _host.Gateway().DuringRefund = () =>
    {
        _host.Hooks().LoseNextSaveResponse(meanwhile);
        return Task.CompletedTask;
    };

    [Fact]
    public async Task Da_luu_bi_tu_choi_thi_lan_lam_lai_bao_bi_tu_choi()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        LoseResultSaveResponse();

        var result = await _host.ApproveAsync(paymentId, refundId);

        DomainAssert.Failed(result, "payment.gateway_declined", ErrorType.Conflict);
        Assert.Equal(FakePaymentGateway.DeclineReason, result.Error.Message);
        Assert.Equal(RefundStatus.Declined, (await _host.RefundRowAsync(refundId)).Status);
        Assert.Equal(0m, (await _host.PaymentAsync(order.OrderId))!.RefundedAmount);
        Assert.Equal(0, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
    }

    [Fact]
    public async Task Hoan_tay_cua_don_da_huy_da_ve_Due_thi_lan_lam_lai_bao_bi_tu_choi()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        _host.Gateway().DuringRefund = async () =>
        {
            await _host.DeliverAsync(Cancel(order));
            _host.Hooks().LoseNextSaveResponse();
        };

        var result = await _host.RefundAsync(payment.Id, 350_000m);

        DomainAssert.Failed(result, "payment.gateway_declined", ErrorType.Conflict);
        Assert.Equal(FakePaymentGateway.DeclineReason, result.Error.Message);
        var refund = Assert.Single((await _host.PaymentAsync(order.OrderId))!.Refunds);
        Assert.Equal((RefundStatus.Due, RefundSource.ManualDue), (refund.Status, refund.Source));
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refund_due"));
    }

    [Fact]
    public async Task Khoan_da_sang_lan_thu_khac_thi_bao_chua_ro_ket_qua()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        // Trước khi lần làm lại đọc khoản, người khác đã bấm thử lại với khóa mới
        LoseResultSaveResponse(() => _host.StopAfterStartingAsync(paymentId, refundId));

        var result = await _host.ApproveAsync(paymentId, refundId);

        DomainAssert.Failed(result, "payment.refund_unconfirmed", ErrorType.Conflict);
        Assert.Equal(RefundStatus.Processing, (await _host.RefundRowAsync(refundId)).Status);
    }

    [Fact]
    public async Task Da_luu_da_hoan_thi_lan_lam_lai_van_bao_thanh_cong_va_khong_cong_tien_lan_hai()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        LoseResultSaveResponse();

        var result = await _host.ApproveAsync(paymentId, refundId);

        DomainAssert.Succeeded(result);
        Assert.Equal((PaymentStatus.Refunded, 350_000m), (result.Value.Status, result.Value.RefundedAmount));
        Assert.Equal(350_000m, (await _host.PaymentAsync(order.OrderId))!.RefundedAmount);
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
        Assert.Single(_host.Gateway().Refunds);
    }
}
