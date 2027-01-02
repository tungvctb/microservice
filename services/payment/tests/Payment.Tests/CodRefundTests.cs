using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Payments.Commands;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Đóng khoản cần hoàn của đơn COD (US-05). Không lần nào được gọi cổng cho khoản "cần hoàn".</summary>
public sealed class CodRefundTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public CodRefundTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetAll();
    }

    /// <summary>Đơn COD đã thu, hoàn tay 100.000 (thành công hoặc mất kết nối), rồi hủy.</summary>
    private async Task<(Guid OrderId, Guid PaymentId, Guid Big, Guid Small)> CodWithManualThenCancelledAsync(
        GatewayMode manual)
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        _host.SignInAsStaff();
        DomainAssert.Succeeded(await _host.SendAsync(new CapturePaymentCommand(payment.Id)));
        _host.Gateway().RefundMode = manual;
        await _host.RefundAsync(payment.Id, 100_000m);
        await _host.DeliverAsync(Cancel(order));

        var refunds = (await _host.PaymentAsync(order.OrderId))!.Refunds;
        return (order.OrderId, payment.Id, refunds.Single(r => r.Amount.Amount == 250_000m).Id,
            refunds.Single(r => r.Amount.Amount == 100_000m).Id);
    }

    [Fact]
    public async Task Da_tra_khach_thi_khoan_thanh_da_hoan_co_ghi_chu_nguoi_luu_va_bao_khach()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var result = await _host.CloseCodAsync(paymentId, refundId, CodCloseOutcome.ReturnedToCustomer);

        DomainAssert.Succeeded(result);
        Assert.Equal((PaymentStatus.Refunded, 350_000m), (result.Value.Status, result.Value.RefundedAmount));
        var row = await _host.RefundRowAsync(refundId);
        Assert.Equal((RefundStatus.Succeeded, "Trả tiền mặt tại shop", _host.CurrentUser.UserId, "quanly@test.local"),
            (row.Status, row.Note, row.ApprovedBy, row.ApprovedByEmail));
        Assert.NotNull(row.ApprovedAtUtc);
        Assert.Null(row.TransactionRef);
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
        Assert.Empty(_host.Gateway().Refunds);
    }

    [Fact]
    public async Task Chua_thu_that_thi_giao_dich_thanh_Cancelled_khong_cong_tien_khong_bao_khach()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var result = await _host.CloseCodAsync(paymentId, refundId, CodCloseOutcome.NotCollected, "Bấm nhầm Thu tiền");

        DomainAssert.Succeeded(result);
        Assert.Equal((PaymentStatus.Cancelled, 0m, 0m, false),
            (result.Value.Status, result.Value.RefundedAmount, result.Value.RefundableAmount, result.Value.CanRefund));
        var row = await _host.RefundRowAsync(refundId);
        Assert.Equal((RefundStatus.NotCollected, "Bấm nhầm Thu tiền", _host.CurrentUser.UserId),
            (row.Status, row.Note, row.ApprovedBy));
        Assert.Equal(0, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
        Assert.Empty(_host.Gateway().Refunds);
        DomainAssert.Failed(await _host.CloseCodAsync(paymentId, refundId, CodCloseOutcome.ReturnedToCustomer),
            "payment.refund_closed", ErrorType.Conflict);
    }

    [Theory]
    [InlineData(null, 0, "Nhập ghi chú")]
    [InlineData("   ", 0, "Nhập ghi chú")]
    [InlineData("", 301, "Tối đa 300 ký tự")]
    [InlineData("", 300, null)]
    [InlineData("  ", 300, null)]
    public async Task Ghi_chu_bo_khoang_trang_hai_dau_roi_moi_dem(string? padding, int length, string? error)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);
        var note = length == 0 ? padding : new string('a', length) + padding;

        var result = await _host.CloseCodAsync(paymentId, refundId, CodCloseOutcome.ReturnedToCustomer, note);

        if (error is null)
        {
            DomainAssert.Succeeded(result);
            Assert.Equal(300, (await _host.RefundRowAsync(refundId)).Note!.Length);
        }
        else
        {
            DomainAssert.Failed(result, "validation.failed", ErrorType.Validation);
            Assert.Equal(error, result.Error.Message);
            Assert.Equal(RefundStatus.Due, (await _host.RefundRowAsync(refundId)).Status);
        }
    }

    [Fact]
    public async Task Thieu_cach_dong_thi_tu_choi()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var result = await _host.SendAsync(new CloseCodRefundCommand(paymentId, refundId, null, "x"));

        DomainAssert.Failed(result, "validation.failed", ErrorType.Validation);
    }

    [Fact]
    public async Task Khoan_can_hoan_cua_don_COD_khong_duyet_qua_cong()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var result = await _host.ApproveAsync(paymentId, refundId);

        DomainAssert.Failed(result, "payment.refund_wrong_method", ErrorType.Conflict);
        Assert.Equal("Khoản này không xử lý theo cách đó được.", result.Error.Message);
        Assert.Empty(_host.Gateway().Refunds);
    }

    [Theory]
    [InlineData(CodCloseOutcome.ReturnedToCustomer)]
    [InlineData(CodCloseOutcome.NotCollected)]
    public async Task Khoan_cua_don_tra_bang_the_khong_dong_theo_cach_COD(CodCloseOutcome outcome)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();

        DomainAssert.Failed(await _host.CloseCodAsync(paymentId, refundId, outcome),
            "payment.refund_wrong_method", ErrorType.Conflict);
        Assert.Equal(RefundStatus.Due, (await _host.RefundRowAsync(refundId)).Status);
    }

    [Fact]
    public async Task Da_hoan_mot_phan_thi_khong_chon_Chua_thu_that_nhung_Da_tra_khach_thi_du()
    {
        var (orderId, paymentId, big, _) = await CodWithManualThenCancelledAsync(GatewayMode.Succeed);

        var notCollected = await _host.CloseCodAsync(paymentId, big, CodCloseOutcome.NotCollected);

        DomainAssert.Failed(notCollected, "payment.refund_already_partial", ErrorType.Conflict);
        Assert.Equal("Giao dịch đã hoàn một phần nên không chọn 'Chưa thu thật' được.", notCollected.Error.Message);
        Assert.Equal(RefundStatus.Due, (await _host.RefundRowAsync(big)).Status);

        DomainAssert.Succeeded(await _host.CloseCodAsync(paymentId, big, CodCloseOutcome.ReturnedToCustomer));
        var saved = (await _host.PaymentAsync(orderId))!;
        Assert.Equal((PaymentStatus.Refunded, 350_000m), (saved.Status, saved.RefundedAmount));
    }

    [Fact]
    public async Task Khoan_do_dang_thu_lai_dung_khoa_cu_cong_tu_choi_thi_ve_Due_roi_dong_ca_hai()
    {
        var (orderId, paymentId, big, small) = await CodWithManualThenCancelledAsync(GatewayMode.ConnectionLost);
        var key = _host.Gateway().Refunds.Single().Key;

        // Còn khoản đang hoàn: chưa chọn "Chưa thu thật" được, cũng không đóng tay khoản đang hoàn
        DomainAssert.Failed(await _host.CloseCodAsync(paymentId, big, CodCloseOutcome.NotCollected),
            "payment.refund_in_progress", ErrorType.Conflict);
        DomainAssert.Failed(await _host.CloseCodAsync(paymentId, small, CodCloseOutcome.ReturnedToCustomer),
            "payment.refund_processing", ErrorType.Conflict);

        _host.Gateway().RefundMode = GatewayMode.Decline;
        DomainAssert.Failed(await _host.ApproveAsync(paymentId, small), "payment.gateway_declined", ErrorType.Conflict);
        Assert.Equal(key, _host.Gateway().Refunds[^1].Key);
        var row = await _host.RefundRowAsync(small);
        Assert.Equal((RefundStatus.Due, RefundSource.ManualDue), (row.Status, row.Source));
        DomainAssert.Failed(await _host.ApproveAsync(paymentId, small),
            "payment.refund_wrong_method", ErrorType.Conflict);

        var calls = _host.Gateway().Refunds.Count;
        DomainAssert.Succeeded(await _host.CloseCodAsync(paymentId, big, CodCloseOutcome.NotCollected, "Chưa thu"));

        var saved = (await _host.PaymentAsync(orderId))!;
        Assert.Equal((PaymentStatus.Cancelled, 0m), (saved.Status, saved.RefundedAmount));
        Assert.All(saved.Refunds, r => Assert.Equal((RefundStatus.NotCollected, "Chưa thu", _host.CurrentUser.UserId),
            (r.Status, r.Note, r.ApprovedBy)));
        Assert.Single(saved.Refunds.Select(r => r.ApprovedAtUtc).Distinct());
        Assert.Equal(calls, _host.Gateway().Refunds.Count);
    }

    [Theory]
    [InlineData(GatewayMode.ConnectionLost)]
    [InlineData(GatewayMode.Decline)]
    public async Task Da_tra_khach_chi_dong_dung_khoan_duoc_chon(GatewayMode manual)
    {
        var (orderId, paymentId, big, small) = await CodWithManualThenCancelledAsync(GatewayMode.ConnectionLost);
        if (manual == GatewayMode.Decline)
        {
            _host.Gateway().RefundMode = GatewayMode.Decline;
            await _host.ApproveAsync(paymentId, small);
        }

        DomainAssert.Succeeded(await _host.CloseCodAsync(paymentId, big, CodCloseOutcome.ReturnedToCustomer));

        var saved = (await _host.PaymentAsync(orderId))!;
        Assert.Equal((PaymentStatus.PartiallyRefunded, 250_000m), (saved.Status, saved.RefundedAmount));
        Assert.Equal(manual == GatewayMode.Decline ? RefundStatus.Due : RefundStatus.Processing,
            saved.Refunds.Single(r => r.Id == small).Status);
    }

    [Fact]
    public async Task Khoan_do_dang_ma_cong_bao_da_hoan_thi_khong_con_chon_Chua_thu_that()
    {
        var (orderId, paymentId, big, small) = await CodWithManualThenCancelledAsync(GatewayMode.ConnectionLost);
        _host.Gateway().RefundMode = GatewayMode.Succeed;
        DomainAssert.Succeeded(await _host.ApproveAsync(paymentId, small));

        DomainAssert.Failed(await _host.CloseCodAsync(paymentId, big, CodCloseOutcome.NotCollected),
            "payment.refund_already_partial", ErrorType.Conflict);

        Assert.Equal(PaymentStatus.PartiallyRefunded, (await _host.PaymentAsync(orderId))!.Status);
        Assert.Equal(RefundStatus.Due, (await _host.RefundRowAsync(big)).Status);
    }

    [Fact]
    public async Task Hai_nguoi_cung_dong_mot_khoan_thi_chi_mot_lua_chon_duoc_luu()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        await _host.RunTogetherAsync(paymentId,
            async () => DomainAssert.Succeeded(
                await _host.CloseCodAsync(paymentId, refundId, CodCloseOutcome.ReturnedToCustomer, "người một")),
            () => Assert.ThrowsAsync<DbUpdateConcurrencyException>(
                () => _host.CloseCodAsync(paymentId, refundId, CodCloseOutcome.NotCollected, "người hai")));

        var row = await _host.RefundRowAsync(refundId);
        Assert.Equal((RefundStatus.Succeeded, "người một"), (row.Status, row.Note));
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
    }
}
