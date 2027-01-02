using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Common;
using Payment.Application.Payments.Commands;
using Payment.Application.Payments.Queries;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Các dòng dữ liệu mẫu của luồng hoàn tiền. Mỗi test một database để đếm cho đúng.</summary>
public sealed class RefundSampleRowTests : IAsyncLifetime
{
    private ServiceTestHost<PaymentDbContext> _host = null!;

    public async Task InitializeAsync() => _host = await PaymentTestHost.StartAsync();

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    /// <summary>Đã hoàn cộng đang giữ không vượt đã thu, và đã hoàn bằng tổng các khoản đã xong.</summary>
    private async Task AssertMoneyAsync(Guid orderId)
    {
        var payment = (await _host.PaymentAsync(orderId))!;
        Assert.True(payment.RefundedAmount + payment.HeldAmount <= payment.Amount.Amount,
            $"đã hoàn {payment.RefundedAmount} + đang giữ {payment.HeldAmount} > đã thu {payment.Amount.Amount}");
        Assert.Equal(payment.Refunds.Where(r => r.Status == RefundStatus.Succeeded).Sum(r => r.Amount.Amount),
            payment.RefundedAmount);
    }

    private async Task<long> NeedsRefundCountAsync() =>
        (await _host.AskAsync(new SearchPaymentsQuery(NeedsRefund: true, PageSize: 1))).Value.TotalCount;

    [Fact]
    public async Task Cong_tra_loi_sau_khi_man_hinh_thoi_cho_thi_ket_qua_van_duoc_luu()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        // Thời hạn rút ngắn: máy chủ chờ cổng 10 giây (thay cho 60), người bấm bỏ đi trước khi cổng trả lời
        _host.Services.GetRequiredService<RefundOptions>().GatewayTimeout = TimeSpan.FromSeconds(10);
        var release = _host.Gateway().HoldRefunds();
        using var screen = new CancellationTokenSource();
        var request = Task.Run(() => _host.SendAsync(new ApproveRefundCommand(paymentId, refundId), screen.Token));
        await Eventually.TrueAsync(() => Task.FromResult(_host.Gateway().Refunds.Count == 1), "lệnh tới cổng");

        await screen.CancelAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.False(request.IsCompleted);
        Assert.Equal(RefundStatus.Processing, (await _host.RefundRowAsync(refundId)).Status);
        release();
        await request;

        Assert.Equal(RefundStatus.Succeeded, (await _host.RefundRowAsync(refundId)).Status);
        var saved = (await _host.PaymentAsync(order.OrderId))!;
        Assert.Equal((PaymentStatus.Refunded, 350_000m), (saved.Status, saved.RefundedAmount));
        Assert.Equal(350_000m, _host.Gateway().TotalPaid);
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
        await AssertMoneyAsync(order.OrderId);
    }

    [Fact]
    public async Task Chua_thu_that_khi_con_khoan_chua_ro_thi_bi_tu_choi_va_khong_gi_doi()
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        _host.SignInAsStaff();
        DomainAssert.Succeeded(await _host.SendAsync(new CapturePaymentCommand(payment.Id)));
        _host.Gateway().RefundMode = GatewayMode.ConnectionLost;
        await _host.RefundAsync(payment.Id, 100_000m);
        await _host.DeliverAsync(Cancel(order));

        async Task<object[]> StateAsync()
        {
            var saved = (await _host.PaymentAsync(order.OrderId))!;
            return saved.Refunds.OrderBy(r => r.Amount.Amount)
                .Select(r => (object)(r.Amount.Amount, r.Status, r.Note, r.ApprovedBy, r.ApprovedAtUtc,
                    r.FailureReason, r.IdempotencyKey))
                .Prepend((saved.Status, saved.RefundedAmount)).ToArray();
        }

        var before = await StateAsync();
        var big = (await _host.PaymentAsync(order.OrderId))!.Refunds.Single(r => r.Amount.Amount == 250_000m);
        Assert.Equal(RefundStatus.Due, big.Status);
        var calls = _host.Gateway().Refunds.Count;

        var result = await _host.CloseCodAsync(payment.Id, big.Id, CodCloseOutcome.NotCollected);

        DomainAssert.Failed(result, "payment.refund_in_progress", ErrorType.Conflict);
        Assert.Equal("Giao dịch này đang có khoản chờ duyệt hoặc đang hoàn.", result.Error.Message);
        Assert.Equal(before, await StateAsync());
        Assert.Equal(calls, _host.Gateway().Refunds.Count);
        await AssertMoneyAsync(order.OrderId);
    }

    [Fact]
    public async Task Hai_nguoi_cung_dong_thi_luu_dung_nguoi_dong_truoc()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);
        var admin = Guid.NewGuid();
        var manager = Guid.NewGuid();

        void SignIn(Guid id, string email, string role)
        {
            _host.CurrentUser.UserId = id;
            _host.CurrentUser.Email = email;
            _host.CurrentUser.Roles = new[] { role };
        }

        await _host.RunTogetherAsync(paymentId,
            async () =>
            {
                SignIn(admin, "admin@test.local", "Admin");
                DomainAssert.Succeeded(await _host.CloseCodAsync(
                    paymentId, refundId, CodCloseOutcome.ReturnedToCustomer, "ghi chú của Admin"));
            },
            async () =>
            {
                // Tới đây người trước đã gắn tên mình vào khoản và đang chờ khóa dòng, đổi người gọi không ảnh hưởng
                SignIn(manager, "manager@test.local", "Manager");
                await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() =>
                    _host.CloseCodAsync(paymentId, refundId, CodCloseOutcome.NotCollected, "ghi chú của Manager"));
            });

        var row = await _host.RefundRowAsync(refundId);
        Assert.Equal((RefundStatus.Succeeded, "ghi chú của Admin", admin, "admin@test.local"),
            (row.Status, row.Note, row.ApprovedBy, row.ApprovedByEmail));
        await AssertMoneyAsync(order.OrderId);
    }

    [Fact]
    public async Task Da_hoan_mot_phan_roi_huy_thi_van_la_hoan_mot_phan()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        DomainAssert.Succeeded(await _host.RefundAsync(payment.Id, 100_000m));

        await _host.DeliverAsync(Cancel(order));

        _host.CurrentUser.Reset();
        _host.CurrentUser.UserId = order.CustomerId;   // khách xem đơn của mình
        var dto = (await _host.AskAsync(new GetPaymentByOrderQuery(order.OrderId))).Value;
        Assert.Equal((PaymentStatus.PartiallyRefunded, 100_000m, 350_000m),
            (dto.Status, dto.RefundedAmount, dto.Amount));
        var due = Assert.Single(dto.Refunds, r => r.Status == RefundStatus.Due);
        Assert.Equal(250_000m, due.Amount);
        // Chỉ có event của lần hoàn tay 100.000: khoản đang chờ chưa được báo là đã hoàn
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
        await AssertMoneyAsync(order.OrderId);
    }

    [Fact]
    public async Task So_giao_dich_can_hoan_giam_mot_sau_tung_lenh_hoan_va_dong_COD()
    {
        var card = await _host.CancelledPaidAsync();
        var returned = await _host.CancelledPaidAsync(PaymentMethod.Cod);
        var notCollected = await _host.CancelledPaidAsync(PaymentMethod.Cod);
        Assert.Equal(3L, await NeedsRefundCountAsync());

        DomainAssert.Succeeded(await _host.ApproveAsync(card.PaymentId, card.RefundId));
        Assert.Equal(2L, await NeedsRefundCountAsync());

        DomainAssert.Succeeded(await _host.CloseCodAsync(
            returned.PaymentId, returned.RefundId, CodCloseOutcome.ReturnedToCustomer));
        Assert.Equal(1L, await NeedsRefundCountAsync());

        DomainAssert.Succeeded(await _host.CloseCodAsync(
            notCollected.PaymentId, notCollected.RefundId, CodCloseOutcome.NotCollected));
        Assert.Equal(0L, await NeedsRefundCountAsync());

        foreach (var orderId in new[] { card.Order.OrderId, returned.Order.OrderId, notCollected.Order.OrderId })
            await AssertMoneyAsync(orderId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tao_thanh_toan_cho_don_da_huy_bao_dung_cau(bool hadPayment)
    {
        var order = Order(PaymentMethod.Cod);
        if (hadPayment) await _host.DeliverAsync(order);
        await _host.DeliverAsync(Cancel(order));
        _host.SignInAsStaff();

        var result = await _host.SendAsync(new ProcessPaymentCommand(order.OrderId, order.CustomerId, 350_000m,
            "VND", PaymentMethod.CreditCard, $"tay-{order.OrderId:N}"));

        DomainAssert.Failed(result, "payment.order_cancelled", ErrorType.Conflict);
        Assert.Equal("Đơn đã hủy nên không thu tiền được.", result.Error.Message);
        Assert.Empty(_host.Gateway().Charges);
        var saved = await _host.PaymentAsync(order.OrderId);
        if (hadPayment) Assert.Equal(PaymentStatus.Cancelled, saved!.Status);
        else Assert.Null(saved);
    }

    [Fact]
    public async Task Huy_don_COD_chua_thu_thi_chi_tiet_thanh_toan_cua_don_la_Cancelled()
    {
        var (order, _) = await _host.PlaceAsync(PaymentMethod.Cod);

        await _host.DeliverAsync(Cancel(order));

        _host.CurrentUser.Reset();
        _host.CurrentUser.UserId = order.CustomerId;
        var result = await _host.AskAsync(new GetPaymentByOrderQuery(order.OrderId));
        DomainAssert.Succeeded(result);
        Assert.Equal(PaymentStatus.Cancelled, result.Value.Status);
        Assert.Empty(result.Value.Refunds);
    }

    [Theory]
    [InlineData(PaymentMethod.CreditCard)]
    [InlineData(PaymentMethod.Cod)]
    public async Task Viec_huy_toi_truoc_thi_chi_tiet_thanh_toan_cua_don_la_chua_co_giao_dich(PaymentMethod method)
    {
        var order = Order(method);
        await _host.DeliverAsync(Cancel(order));
        await _host.DeliverAsync(order);
        Assert.Empty(_host.Bus.MessagesFor(order.OrderId.ToString()));   // xử lý xong, không vào DLQ

        _host.CurrentUser.UserId = order.CustomerId;
        var result = await _host.AskAsync(new GetPaymentByOrderQuery(order.OrderId));

        DomainAssert.Failed(result, "payment.not_found_for_order", ErrorType.NotFound);
        Assert.Empty(_host.Gateway().Charges);
    }
}
