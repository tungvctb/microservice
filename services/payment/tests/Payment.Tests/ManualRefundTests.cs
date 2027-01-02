using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Exceptions;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Payments.Commands;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Hoàn tay (US-03), gồm đơn bị hủy trong lúc đang hoàn.</summary>
public sealed class ManualRefundTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public ManualRefundTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetAll();
    }

    private async Task<(OrderPlacedIntegrationEvent Order, Guid PaymentId)> PaidAsync()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        return (order, payment.Id);
    }

    /// <summary>Các khoản của giao dịch, dạng (số tiền, trạng thái, nguồn), xếp theo số tiền giảm dần.</summary>
    private async Task<(decimal, RefundStatus, RefundSource)[]> RefundsAsync(Guid orderId) =>
        (await _host.PaymentAsync(orderId))!.Refunds.OrderByDescending(r => r.Amount.Amount)
            .Select(r => (r.Amount.Amount, r.Status, r.Source)).ToArray();

    [Fact]
    public async Task Hoan_mot_phan_thi_cong_vao_so_da_hoan_va_bao_khach_chu_giao_dich()
    {
        var (order, paymentId) = await PaidAsync();

        var result = await _host.RefundAsync(paymentId, 100_000m, expected: 0);

        DomainAssert.Succeeded(result);
        Assert.Equal((PaymentStatus.PartiallyRefunded, 100_000m, 250_000m, true),
            (result.Value.Status, result.Value.RefundedAmount, result.Value.RefundableAmount, result.Value.CanRefund));
        var row = await _host.RefundRowAsync(result.Value.Refunds.Single().Id);
        Assert.StartsWith("GW-", row.TransactionRef);
        Assert.Equal((RefundStatus.Succeeded, _host.CurrentUser.UserId, "quanly@test.local"),
            (row.Status, row.ApprovedBy, row.ApprovedByEmail));
        Assert.NotNull(row.CompletedAtUtc);

        var refunded = (await _host.OutboxForAsync(order.OrderId)).Single(m => m.EventType == "payment.refunded")
            .ReadAs<PaymentRefundedIntegrationEvent>();
        Assert.Equal((order.CustomerId, row.Id, 100_000m, "VND"),
            (refunded.CustomerId, refunded.RefundId, refunded.Amount, refunded.Currency));
    }

    [Theory]
    [InlineData("due")]
    [InlineData("processing")]
    [InlineData("unconfirmed")]
    [InlineData("declined")]
    public async Task Dang_co_khoan_giu_tien_thi_khong_hoan_tay_duoc(string state)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync();
        if (state == "processing") await _host.StopAfterStartingAsync(paymentId, refundId);
        if (state is "unconfirmed" or "declined")
        {
            _host.Gateway().RefundMode = state == "declined" ? GatewayMode.Decline : GatewayMode.ConnectionLost;
            await _host.ApproveAsync(paymentId, refundId);
        }

        var calls = _host.Gateway().Refunds.Count;

        var result = await _host.RefundAsync(paymentId, 50_000m);

        DomainAssert.Failed(result, "payment.refund_in_progress", ErrorType.Conflict);
        Assert.Equal("Giao dịch này đang có khoản chờ duyệt hoặc đang hoàn.", result.Error.Message);
        Assert.Equal(calls, _host.Gateway().Refunds.Count);
        var dto = (await _host.AskAsync(new Payment.Application.Payments.Queries.GetPaymentByIdQuery(paymentId))).Value;
        Assert.False(dto.CanRefund);
    }

    [Fact]
    public async Task Cong_tu_choi_don_khong_huy_thi_khoan_Declined_va_van_hoan_lai_duoc()
    {
        var (order, paymentId) = await PaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;

        var declined = await _host.RefundAsync(paymentId, 100_000m);

        DomainAssert.Failed(declined, "payment.gateway_declined", ErrorType.Conflict);
        Assert.Equal(FakePaymentGateway.DeclineReason, declined.Error.Message);
        Assert.Equal(new[] { (100_000m, RefundStatus.Declined, RefundSource.Manual) }, await RefundsAsync(order.OrderId));
        var saved = (await _host.PaymentAsync(order.OrderId))!;
        Assert.Equal((PaymentStatus.Captured, 0m, 350_000m), (saved.Status, saved.RefundedAmount, saved.RefundableAmount));
        Assert.Equal(0, await _host.CountEventsAsync(order.OrderId, "payment.refund_due"));

        _host.Gateway().RefundMode = GatewayMode.Succeed;
        DomainAssert.Succeeded(await _host.RefundAsync(paymentId, 100_000m));
        // Lần hoàn mới dùng khóa mới
        Assert.Equal(2, _host.Gateway().Refunds.Select(r => r.Key).Distinct().Count());
    }

    [Theory]
    [InlineData(GatewayMode.ConnectionLost)]
    [InlineData(GatewayMode.PaidButConnectionLost)]
    public async Task Chua_ro_ket_qua_thi_thu_lai_dung_khoa_cu_va_khach_chi_duoc_tra_mot_lan(GatewayMode first)
    {
        var (order, paymentId) = await PaidAsync();
        _host.Gateway().RefundMode = first;

        var result = await _host.RefundAsync(paymentId, 100_000m);

        DomainAssert.Failed(result, "payment.refund_unconfirmed", ErrorType.Conflict);
        Assert.Equal("Chưa rõ kết quả, xem lại trạng thái trước khi bấm lần nữa.", result.Error.Message);
        var refund = Assert.Single((await _host.PaymentAsync(order.OrderId))!.Refunds);
        Assert.Equal((RefundStatus.Processing, "Không nhận được trả lời từ cổng thanh toán."),
            (refund.Status, refund.FailureReason));

        _host.Gateway().RefundMode = GatewayMode.Succeed;
        var retried = await _host.ApproveAsync(paymentId, refund.Id);

        DomainAssert.Succeeded(retried);
        Assert.Equal(100_000m, retried.Value.RefundedAmount);
        Assert.Equal(100_000m, _host.Gateway().TotalPaid);
        Assert.Single(_host.Gateway().Refunds.Select(r => r.Key).Distinct());
    }

    [Theory]
    [InlineData(350_000)]
    [InlineData(100_000)]
    public async Task Gui_lai_yeu_cau_cu_sau_khi_nguoi_truoc_hoan_xong_thi_bi_tu_choi(decimal amount)
    {
        var (_, paymentId) = await PaidAsync();
        DomainAssert.Succeeded(await _host.RefundAsync(paymentId, amount, expected: 0));

        var again = await _host.RefundAsync(paymentId, amount, expected: 0);

        // Cả khi đã hoàn đủ: phải là câu "dữ liệu đã đổi", không phải "chỉ hoàn được giao dịch đã thu"
        DomainAssert.Failed(again, "concurrency.conflict", ErrorType.Conflict);
        Assert.Equal("Dữ liệu vừa được người khác thay đổi. Vui lòng tải lại rồi thử lại.", again.Error.Message);
        Assert.Single(_host.Gateway().Refunds);
    }

    [Theory]
    [InlineData(350_000)]
    [InlineData(100_000)]
    public async Task Hai_nguoi_cung_doc_roi_cung_bam_thi_cong_chi_nhan_mot_lenh(decimal amount)
    {
        var (order, paymentId) = await PaidAsync();

        await _host.RunTogetherAsync(paymentId,
            async () => DomainAssert.Succeeded(await _host.RefundAsync(paymentId, amount, expected: 0)),
            () => Assert.ThrowsAsync<DbUpdateConcurrencyException>(
                () => _host.RefundAsync(paymentId, amount, expected: 0)));

        Assert.Single(_host.Gateway().Refunds);
        Assert.Equal(amount, (await _host.PaymentAsync(order.OrderId))!.RefundedAmount);
    }

    [Theory]
    [InlineData(100_000, GatewayMode.Succeed)]
    [InlineData(100_000, GatewayMode.Decline)]
    [InlineData(350_000, GatewayMode.Succeed)]
    [InlineData(350_000, GatewayMode.Decline)]
    public async Task Don_bi_huy_khi_dang_goi_cong_thi_ket_qua_van_duoc_luu(decimal amount, GatewayMode mode)
    {
        var (order, paymentId) = await PaidAsync();
        _host.Gateway().RefundMode = mode;
        _host.Gateway().DuringRefund = () => _host.DeliverAsync(Cancel(order));

        var result = await _host.RefundAsync(paymentId, amount);

        var rest = 350_000m - amount;
        if (mode == GatewayMode.Succeed)
        {
            DomainAssert.Succeeded(result);
            Assert.Equal(amount, result.Value.RefundedAmount);
            var expected = new List<(decimal, RefundStatus, RefundSource)>
                { (amount, RefundStatus.Succeeded, RefundSource.Manual) };
            if (rest > 0) expected.Add((rest, RefundStatus.Due, RefundSource.OrderCancelled));
            Assert.Equal(expected.OrderByDescending(e => e.Item1), await RefundsAsync(order.OrderId));
        }
        else
        {
            DomainAssert.Failed(result, "payment.gateway_declined", ErrorType.Conflict);
            var refunds = await RefundsAsync(order.OrderId);
            Assert.All(refunds, r => Assert.Equal(RefundStatus.Due, r.Item2));
            Assert.Equal(350_000m, refunds.Sum(r => r.Item1));
            Assert.Contains((amount, RefundStatus.Due, RefundSource.ManualDue), refunds);
            Assert.Equal(rest > 0 ? 2 : 1, refunds.Length);
            Assert.Equal(refunds.Length, await _host.CountEventsAsync(order.OrderId, "payment.refund_due"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Viec_huy_chen_vao_quanh_lan_doc_dau_huy_thi_van_ra_mot_khoan_can_hoan(bool beforeMarkerRead)
    {
        var (order, paymentId) = await PaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        _host.Gateway().DuringRefund = () =>
        {
            // Đặt móc lúc đang gọi cổng: lần đọc dấu hủy kế tiếp là của bước lưu kết quả
            Task CancelOrder() => _host.DeliverAsync(Cancel(order));
            if (beforeMarkerRead) _host.Hooks().BeforeNextMarkerRead(CancelOrder);   // giữa đọc payments và đọc dấu hủy
            else _host.Hooks().AfterNextMarkerRead(CancelOrder);                     // giữa đọc dấu hủy và lưu
            return Task.CompletedTask;
        };

        await _host.RefundAsync(paymentId, 350_000m);

        Assert.Equal(new[] { (350_000m, RefundStatus.Due, RefundSource.ManualDue) }, await RefundsAsync(order.OrderId));
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refund_due"));
    }

    [Fact]
    public async Task Huy_cung_luc_voi_hoan_tay_mot_phan_ma_hoan_tay_luu_truoc_thi_tong_khong_qua_so_da_thu()
    {
        var (order, paymentId) = await PaidAsync();

        await _host.RunTogetherAsync(paymentId,
            async () => DomainAssert.Succeeded(await _host.RefundAsync(paymentId, 100_000m)),
            () => _host.DeliverAsync(Cancel(order)));

        Assert.Equal(new[]
        {
            (250_000m, RefundStatus.Due, RefundSource.OrderCancelled),
            (100_000m, RefundStatus.Succeeded, RefundSource.Manual)
        }, await RefundsAsync(order.OrderId));
    }

    [Fact]
    public async Task Huy_cung_luc_voi_hoan_tay_ma_viec_huy_luu_truoc_thi_hoan_tay_bi_chan()
    {
        var (order, paymentId) = await PaidAsync();

        await _host.RunTogetherAsync(paymentId,
            () => _host.DeliverAsync(Cancel(order)),
            () => Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _host.RefundAsync(paymentId, 100_000m)));

        Assert.Equal(new[] { (350_000m, RefundStatus.Due, RefundSource.OrderCancelled) },
            await RefundsAsync(order.OrderId));
        Assert.Empty(_host.Gateway().Refunds);
    }

    [Fact]
    public async Task Khoan_ManualDue_duyet_lai_ma_cong_tu_choi_nua_thi_van_dem_va_thu_lai_duoc()
    {
        var (order, paymentId) = await PaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        _host.Gateway().DuringRefund = () => _host.DeliverAsync(Cancel(order));
        await _host.RefundAsync(paymentId, 350_000m);
        _host.Gateway().DuringRefund = null;
        var id = (await _host.PaymentAsync(order.OrderId))!.Refunds.Single().Id;

        DomainAssert.Failed(await _host.ApproveAsync(paymentId, id), "payment.gateway_declined", ErrorType.Conflict);

        var refund = await _host.RefundRowAsync(id);
        Assert.Equal((RefundStatus.Declined, RefundSource.ManualDue, true),
            (refund.Status, refund.Source, refund.HoldsMoney));
        var page = (await _host.AskAsync(new Payment.Application.Payments.Queries.SearchPaymentsQuery(
            OrderId: order.OrderId, NeedsRefund: true))).Value;
        Assert.True(Assert.Single(page.Items).Refunds.Single().CanApprove);
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refund_due"));
    }

    [Fact]
    public async Task Khoan_hoan_tay_bi_tu_choi_tu_truoc_thi_khong_dem_va_khoan_can_hoan_du_ca()
    {
        var (order, paymentId) = await PaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        await _host.RefundAsync(paymentId, 100_000m);

        await _host.DeliverAsync(Cancel(order));

        Assert.Equal(new[]
        {
            (350_000m, RefundStatus.Due, RefundSource.OrderCancelled),
            (100_000m, RefundStatus.Declined, RefundSource.Manual)
        }, await RefundsAsync(order.OrderId));
        var dto = (await _host.AskAsync(new Payment.Application.Payments.Queries.GetPaymentByIdQuery(paymentId))).Value;
        var old = dto.Refunds.Single(r => r.Status == RefundStatus.Declined);
        Assert.Equal((false, false), (old.CanApprove, old.CanCloseCod));
        DomainAssert.Failed(await _host.ApproveAsync(paymentId, old.Id), "payment.refund_closed", ErrorType.Conflict);
    }

    [Theory]
    [InlineData(GatewayMode.Succeed)]
    [InlineData(GatewayMode.Decline)]
    public async Task Khoan_chua_ro_ket_qua_luc_don_huy_giu_nguyen_roi_thu_lai(GatewayMode retry)
    {
        var (order, paymentId) = await PaidAsync();
        _host.Gateway().RefundMode = GatewayMode.ConnectionLost;
        await _host.RefundAsync(paymentId, 100_000m);

        await _host.DeliverAsync(Cancel(order));

        Assert.Equal(new[]
        {
            (250_000m, RefundStatus.Due, RefundSource.OrderCancelled),
            (100_000m, RefundStatus.Processing, RefundSource.Manual)
        }, await RefundsAsync(order.OrderId));

        _host.Gateway().RefundMode = retry;
        var id = (await _host.PaymentAsync(order.OrderId))!.Refunds.Single(r => r.Status == RefundStatus.Processing).Id;
        await _host.ApproveAsync(paymentId, id);

        Assert.Equal(new[]
        {
            (250_000m, RefundStatus.Due, RefundSource.OrderCancelled),
            retry == GatewayMode.Succeed
                ? (100_000m, RefundStatus.Succeeded, RefundSource.Manual)
                : (100_000m, RefundStatus.Due, RefundSource.ManualDue)
        }, await RefundsAsync(order.OrderId));
        Assert.Equal(retry == GatewayMode.Succeed ? 1 : 2,
            await _host.CountEventsAsync(order.OrderId, "payment.refund_due"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(250_001)]
    public async Task So_tien_ngoai_khoang_thi_tu_choi_va_cong_khong_nhan_lenh(decimal amount)
    {
        var (order, paymentId) = await PaidAsync();
        DomainAssert.Succeeded(await _host.RefundAsync(paymentId, 100_000m));

        if (amount == 0)
            DomainAssert.Failed(await _host.RefundAsync(paymentId, amount), "validation.failed", ErrorType.Validation);
        else
            await Assert.ThrowsAsync<DomainException>(() => _host.RefundAsync(paymentId, amount));

        Assert.Single(_host.Gateway().Refunds);
        Assert.Equal(100_000m, (await _host.PaymentAsync(order.OrderId))!.RefundedAmount);
    }

    [Theory]
    [InlineData(250_000, 10, true)]
    [InlineData(50_000, 300, true)]
    [InlineData(50_000, 301, false)]
    [InlineData(50_000, 0, false)]
    public async Task Ly_do_va_so_tien_o_bien(decimal amount, int reasonLength, bool accepted)
    {
        var (_, paymentId) = await PaidAsync();
        DomainAssert.Succeeded(await _host.RefundAsync(paymentId, 100_000m));

        var result = await _host.RefundAsync(paymentId, amount, reason: new string('a', reasonLength));

        Assert.Equal(accepted, result.IsSuccess);
        if (accepted && amount == 250_000m) Assert.Equal(PaymentStatus.Refunded, result.Value.Status);
        Assert.Equal(accepted ? 2 : 1, _host.Gateway().Refunds.Count);
    }
}
