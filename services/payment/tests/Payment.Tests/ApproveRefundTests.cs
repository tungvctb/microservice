using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Common;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Duyệt khoản cần hoàn và thử lại (US-02, US-08).</summary>
public sealed class ApproveRefundTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public ApproveRefundTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetAll();
    }

    [Fact]
    public async Task Duyet_xong_thi_tien_duoc_hoan_dung_mot_lenh()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();

        var result = await _host.ApproveAsync(paymentId, refundId);

        DomainAssert.Succeeded(result);
        Assert.Equal((PaymentStatus.Refunded, 350_000m), (result.Value.Status, result.Value.RefundedAmount));
        Assert.Equal(350_000m, Assert.Single(_host.Gateway().Refunds).Amount);
        var row = await _host.RefundRowAsync(refundId);
        Assert.Equal((RefundStatus.Succeeded, _host.CurrentUser.UserId), (row.Status, row.ApprovedBy));
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("lost")]
    [InlineData("timeout")]
    public async Task Cong_tu_choi_hoac_khong_tra_loi_thi_khoan_con_nguyen(string how)
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        var release = () => { };
        if (how == "decline") _host.Gateway().RefundMode = GatewayMode.Decline;
        if (how == "lost") _host.Gateway().RefundMode = GatewayMode.ConnectionLost;
        if (how == "timeout")
        {
            _host.Services.GetRequiredService<RefundOptions>().GatewayTimeout = TimeSpan.FromMilliseconds(200);
            release = _host.Gateway().HoldRefunds();   // cổng giả không nghe token, như cổng treo
        }

        var result = await _host.ApproveAsync(paymentId, refundId);
        release();

        var declined = how == "decline";
        DomainAssert.Failed(result, declined ? "payment.gateway_declined" : "payment.refund_unconfirmed",
            ErrorType.Conflict);
        var row = await _host.RefundRowAsync(refundId);
        Assert.Equal((declined ? RefundStatus.Declined : RefundStatus.Processing,
                declined ? FakePaymentGateway.DeclineReason : "Không nhận được trả lời từ cổng thanh toán.", 350_000m),
            (row.Status, row.FailureReason, row.Amount.Amount));
        var saved = (await _host.PaymentAsync(order.OrderId))!;
        Assert.Equal((PaymentStatus.Captured, 0m), (saved.Status, saved.RefundedAmount));
        Assert.Equal(0, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
    }

    [Theory]
    [InlineData(GatewayMode.Decline, false)]
    [InlineData(GatewayMode.ConnectionLost, true)]
    [InlineData(GatewayMode.PaidButConnectionLost, true)]
    public async Task Thu_lai_khong_hoan_hai_lan_va_chi_doi_khoa_khi_cong_tu_choi(GatewayMode first, bool sameKey)
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = first;
        await _host.ApproveAsync(paymentId, refundId);
        _host.Gateway().RefundMode = GatewayMode.Succeed;

        var result = await _host.ApproveAsync(paymentId, refundId);

        DomainAssert.Succeeded(result);
        Assert.Equal(350_000m, _host.Gateway().TotalPaid);
        var keys = _host.Gateway().Refunds.Select(r => r.Key).ToArray();
        Assert.Equal(sameKey, keys[0] == keys[1]);
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Service_dung_sau_khi_luu_dang_hoan_thi_thu_lai_sau_5_phut_voi_khoa_cu(bool gatewayHadPaid)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();
        await _host.StopAfterStartingAsync(paymentId, refundId);
        var key = (await _host.RefundRowAsync(refundId)).IdempotencyKey!;
        if (gatewayHadPaid) await _host.Gateway().RefundAsync("TXN", 350_000m, key);
        _host.Clock().Advance(TimeSpan.FromMinutes(6));

        DomainAssert.Succeeded(await _host.ApproveAsync(paymentId, refundId));

        Assert.Equal(key, _host.Gateway().Refunds[^1].Key);
        Assert.Equal(350_000m, _host.Gateway().TotalPaid);
    }

    [Theory]
    [InlineData(300, false)]
    [InlineData(301, true)]
    public async Task Dung_5_phut_thi_tu_choi_qua_5_phut_thi_nhan(int seconds, bool accepted)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();
        await _host.StopAfterStartingAsync(paymentId, refundId);
        _host.Clock().Advance(TimeSpan.FromSeconds(seconds));

        var result = await _host.ApproveAsync(paymentId, refundId);

        if (accepted) DomainAssert.Succeeded(result);
        else DomainAssert.Failed(result, "payment.refund_processing", ErrorType.Conflict);
        Assert.Equal(accepted ? 1 : 0, _host.Gateway().Refunds.Count);
    }

    [Fact]
    public async Task Chua_ro_ket_qua_thi_thu_lai_ngay_duoc()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = GatewayMode.ConnectionLost;
        await _host.ApproveAsync(paymentId, refundId);
        _host.Gateway().RefundMode = GatewayMode.Succeed;
        _host.Clock().Advance(TimeSpan.FromMinutes(1));

        DomainAssert.Succeeded(await _host.ApproveAsync(paymentId, refundId));
    }

    [Fact]
    public async Task Khoan_da_hoan_thi_khong_duyet_lai_va_khoan_la_khong_tim_thay()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();
        DomainAssert.Succeeded(await _host.ApproveAsync(paymentId, refundId));

        var again = await _host.ApproveAsync(paymentId, refundId);
        var missing = await _host.ApproveAsync(paymentId, Guid.NewGuid());

        DomainAssert.Failed(again, "payment.refund_closed", ErrorType.Conflict);
        Assert.Equal("Khoản hoàn này đã xử lý xong. Vui lòng tải lại trang.", again.Error.Message);
        DomainAssert.Failed(missing, "payment.refund_not_found", ErrorType.NotFound);
        Assert.Equal("Không tìm thấy khoản hoàn này.", missing.Error.Message);
        Assert.Single(_host.Gateway().Refunds);
    }

    [Fact]
    public async Task Hai_nguoi_cung_duyet_thi_cong_chi_nhan_mot_lenh()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();

        await _host.RunTogetherAsync(paymentId,
            async () => DomainAssert.Succeeded(await _host.ApproveAsync(paymentId, refundId)),
            () => Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _host.ApproveAsync(paymentId, refundId)));

        Assert.Single(_host.Gateway().Refunds);
    }

    [Fact]
    public async Task Nguoi_duyet_sau_vai_giay_khi_khoan_con_dang_hoan_thi_bi_tu_choi()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();
        var release = _host.Gateway().HoldRefunds();
        var first = Task.Run(() => _host.ApproveAsync(paymentId, refundId));
        await Eventually.TrueAsync(() => Task.FromResult(_host.Gateway().Refunds.Count == 1), "lệnh đầu tới cổng");

        var second = await _host.ApproveAsync(paymentId, refundId);
        release();

        DomainAssert.Failed(second, "payment.refund_processing", ErrorType.Conflict);
        Assert.Equal("Khoản này đang được hoàn. Vui lòng chờ ít phút rồi tải lại trang.", second.Error.Message);
        DomainAssert.Succeeded(await first);
        Assert.Single(_host.Gateway().Refunds);
    }

    [Fact]
    public async Task Hai_lan_goi_cung_khoa_deu_co_ket_qua_thi_chi_cong_tien_va_bao_mot_lan()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        var release = _host.Gateway().HoldRefunds();
        var first = Task.Run(() => _host.ApproveAsync(paymentId, refundId));
        await Eventually.TrueAsync(() => Task.FromResult(_host.Gateway().Refunds.Count == 1), "lệnh đầu tới cổng");
        _host.Clock().Advance(TimeSpan.FromMinutes(6));   // lệnh đầu treo quá 5 phút, người khác thử lại
        var second = Task.Run(() => _host.ApproveAsync(paymentId, refundId));
        await Eventually.TrueAsync(() => Task.FromResult(_host.Gateway().Refunds.Count == 2), "lệnh sau tới cổng");
        release();

        DomainAssert.Succeeded(await first);
        DomainAssert.Succeeded(await second);
        Assert.Equal(350_000m, (await _host.PaymentAsync(order.OrderId))!.RefundedAmount);
        Assert.Equal(350_000m, _host.Gateway().TotalPaid);
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
    }

    [Fact]
    public async Task Request_bi_ngat_sau_khi_cong_da_hoan_thi_ket_qua_van_duoc_luu()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        using var request = new CancellationTokenSource();
        _host.Gateway().DuringRefund = () => request.CancelAsync();

        var result = await _host.SendAsync(
            new Payment.Application.Payments.Commands.ApproveRefundCommand(paymentId, refundId), request.Token);

        DomainAssert.Succeeded(result);
        Assert.Equal(RefundStatus.Succeeded, (await _host.RefundRowAsync(refundId)).Status);
        Assert.Equal(350_000m, (await _host.PaymentAsync(order.OrderId))!.RefundedAmount);
    }

    [Theory]
    [InlineData("due")]
    [InlineData("unconfirmed")]
    [InlineData("processing")]
    public async Task Duyet_khoan_nay_khong_dong_toi_khoan_kia(string other)
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        _host.Gateway().RefundMode = GatewayMode.ConnectionLost;
        await _host.RefundAsync(payment.Id, 100_000m);
        await _host.DeliverAsync(Cancel(order));
        var refunds = (await _host.PaymentAsync(order.OrderId))!.Refunds;
        var small = refunds.Single(r => r.Amount.Amount == 100_000m).Id;
        var big = refunds.Single(r => r.Amount.Amount == 250_000m).Id;
        if (other == "due")
        {
            _host.Gateway().RefundMode = GatewayMode.Decline;
            await _host.ApproveAsync(payment.Id, small);   // bị từ chối nên về "cần hoàn"
        }
        if (other == "processing") await _host.StopAfterStartingAsync(payment.Id, small);

        _host.Gateway().RefundMode = GatewayMode.Succeed;
        var result = await _host.ApproveAsync(payment.Id, big);

        DomainAssert.Succeeded(result);
        Assert.Equal((PaymentStatus.PartiallyRefunded, 250_000m), (result.Value.Status, result.Value.RefundedAmount));
        var left = result.Value.Refunds.Single(r => r.Id == small);
        Assert.Equal(other == "due" ? RefundStatus.Due : RefundStatus.Processing, left.Status);
        Assert.Equal(other != "processing", left.CanApprove);
        Assert.Single((await _host.AskAsync(new Payment.Application.Payments.Queries.SearchPaymentsQuery(
            OrderId: order.OrderId, NeedsRefund: true))).Value.Items);
    }
}
