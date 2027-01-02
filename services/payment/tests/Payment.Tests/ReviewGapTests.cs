using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Exceptions;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Payment.Api.Controllers;
using Payment.Application.Common;
using Payment.Application.Payments.Commands;
using Payment.Application.Payments.Queries;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Các ca ở biên: số tiền trong event, nút trên DTO, controller, ghi trùng khóa.</summary>
public sealed class ReviewGapTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public ReviewGapTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetAll();
    }

    private async Task<decimal[]> DueAmountsAsync(Guid orderId) => (await _host.OutboxForAsync(orderId))
        .Where(m => m.EventType == "payment.refund_due")
        .Select(m => m.ReadAs<PaymentRefundDueIntegrationEvent>().Amount)
        .OrderDescending().ToArray();

    private async Task<PaymentDto> DtoAsync(Guid paymentId) =>
        (await _host.AskAsync(new GetPaymentByIdQuery(paymentId))).Value;

    private async Task<long> NeedsRefundCountAsync(Guid orderId) =>
        (await _host.AskAsync(new SearchPaymentsQuery(OrderId: orderId, NeedsRefund: true))).Value.TotalCount;

    [Fact]
    public async Task Hoan_tay_du_roi_moi_huy_thi_khong_co_khoan_va_khong_dem()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        DomainAssert.Succeeded(await _host.RefundAsync(payment.Id, 350_000m));

        await _host.DeliverAsync(Cancel(order));

        Assert.Single((await _host.PaymentAsync(order.OrderId))!.Refunds);
        Assert.Empty(await DueAmountsAsync(order.OrderId));
        Assert.Equal(0L, await NeedsRefundCountAsync(order.OrderId));
    }

    [Fact]
    public async Task Don_cod_da_thu_bi_huy_thi_event_ghi_du_so_tien()
    {
        var (order, _, _) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        Assert.Equal(new[] { 350_000m }, await DueAmountsAsync(order.OrderId));
    }

    [Fact]
    public async Task Da_hoan_tay_mot_phan_roi_huy_thi_event_ghi_phan_con_lai()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        await _host.RefundAsync(payment.Id, 100_000m);

        await _host.DeliverAsync(Cancel(order));

        Assert.Equal(new[] { 250_000m }, await DueAmountsAsync(order.OrderId));
    }

    [Fact]
    public async Task Hoan_tay_dang_cho_cong_bi_tu_choi_thi_hai_event_dung_so_tien()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        _host.Gateway().DuringRefund = () => _host.DeliverAsync(Cancel(order));

        await _host.RefundAsync(payment.Id, 100_000m);

        Assert.Equal(new[] { 250_000m, 100_000m }, await DueAmountsAsync(order.OrderId));
    }

    [Theory]
    [InlineData(GatewayMode.Decline, true, 0)]
    [InlineData(GatewayMode.ConnectionLost, false, 1)]
    public async Task Nut_hoan_tien_va_so_dem_sau_khi_hoan_tay_hong(GatewayMode mode, bool canRefund, int counted)
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        _host.Gateway().RefundMode = mode;

        await _host.RefundAsync(payment.Id, 100_000m);

        var dto = await DtoAsync(payment.Id);
        Assert.Equal(canRefund, dto.CanRefund);
        Assert.Equal(mode == GatewayMode.ConnectionLost, dto.Refunds.Single().CanApprove);
        Assert.Equal((long)counted, await NeedsRefundCountAsync(order.OrderId));
    }

    [Fact]
    public async Task Khoan_dang_hoan_cua_don_cod_co_nut_thu_lai_khong_co_nut_dong_tay()
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        _host.SignInAsStaff();
        DomainAssert.Succeeded(await _host.SendAsync(new CapturePaymentCommand(payment.Id)));
        _host.Gateway().RefundMode = GatewayMode.ConnectionLost;
        await _host.RefundAsync(payment.Id, 100_000m);
        await _host.DeliverAsync(Cancel(order));

        var stuck = (await DtoAsync(payment.Id)).Refunds.Single(r => r.Status == RefundStatus.Processing);

        Assert.Equal((true, false), (stuck.CanApprove, stuck.CanCloseCod));
    }

    [Fact]
    public async Task Hai_nguoi_cung_thu_lai_khoan_chua_ro_ket_qua_thi_chi_mot_lenh_duoc_di()
    {
        var (order, paymentId, refundId) = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = GatewayMode.PaidButConnectionLost;
        await _host.ApproveAsync(paymentId, refundId);
        _host.Gateway().RefundMode = GatewayMode.Succeed;

        await _host.RunTogetherAsync(paymentId,
            async () => DomainAssert.Succeeded(await _host.ApproveAsync(paymentId, refundId)),
            () => Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _host.ApproveAsync(paymentId, refundId)));

        Assert.Equal(2, _host.Gateway().Refunds.Count);   // lần đầu và đúng một lần thử lại
        Assert.Equal(350_000m, _host.Gateway().TotalPaid);
        Assert.Equal(1, await _host.CountEventsAsync(order.OrderId, "payment.refunded"));
    }

    [Fact]
    public async Task Trung_khoa_mot_khoan_moi_don_huy_thi_doc_lai_roi_lam_lai()
    {
        var (order, payment) = await _host.PlaceAsync();

        // Một lượt khác đã chèn khoản của đơn hủy nhưng chưa commit, và không đổi dòng giao dịch
        await using var holder = new NpgsqlConnection(_host.Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand("""
                         INSERT INTO payment.refunds ("Id", payment_id, reason, created_at_utc, amount, currency,
                             status, source)
                         VALUES (@id, @payment, 'Đơn đã hủy', now(), 350000, 'VND', 'Due', 'OrderCancelled')
                         """, holder, transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("payment", payment.Id);
            await insert.ExecuteNonQueryAsync();
        }

        var delivery = Task.Run(() => _host.DeliverAsync(Cancel(order)));
        await Eventually.TrueAsync(async () => await _host.Database.WaitingOnLockAsync() == 1,
            "việc xử lý hủy chờ chỉ mục duy nhất", diagnostics: _host.Problems);
        await transaction.CommitAsync();
        await delivery;

        Assert.Single((await _host.PaymentAsync(order.OrderId))!.Refunds);
        Assert.Empty(_host.Bus.MessagesFor(order.OrderId.ToString()));   // không vào DLQ
        Assert.Empty(await DueAmountsAsync(order.OrderId));              // lần lưu hỏng không để lại event
    }

    [Fact]
    public async Task Luu_ket_qua_hong_sau_khi_cong_tra_loi_thi_bao_chua_ro_va_giu_khoan_dang_hoan()
    {
        var (_, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        _host.Gateway().DuringRefund = () =>
        {
            _host.Hooks().BeforeNextMarkerRead(() => throw new InvalidOperationException("DB tắt"));
            return Task.CompletedTask;
        };

        var result = await _host.RefundAsync(payment.Id, 100_000m);

        DomainAssert.Failed(result, "payment.refund_unconfirmed", ErrorType.Conflict);
        Assert.Equal(RefundStatus.Processing, (await _host.PaymentAsync(payment.OrderId))!.Refunds.Single().Status);
    }

    [Fact]
    public async Task Khong_danh_dau_that_bai_duoc_giao_dich_da_hoan_mot_phan()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        DomainAssert.Succeeded(await _host.RefundAsync(payment.Id, 100_000m));

        await Assert.ThrowsAsync<DomainException>(() => _host.SendAsync(new FailPaymentCommand(payment.Id, "x")));

        Assert.Equal(PaymentStatus.PartiallyRefunded, (await _host.PaymentAsync(order.OrderId))!.Status);
        Assert.Equal(0, await _host.CountEventsAsync(order.OrderId, "payment.failed"));
    }

    [Fact]
    public async Task Bao_hoan_tien_di_theo_chu_giao_dich_khong_theo_khach_ghi_tren_don_huy()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        // Nhân viên nhập nhầm khách: dấu đơn hủy mang mã khách khác với giao dịch
        var other = Guid.NewGuid();
        await _host.DeliverAsync(Cancel(order) with { CustomerId = other });
        var refundId = (await _host.PaymentAsync(order.OrderId))!.Refunds.Single().Id;

        DomainAssert.Succeeded(await _host.ApproveAsync(payment.Id, refundId));

        var marker = await _host.WithDbAsync(db => db.CancelledOrders.SingleAsync(o => o.OrderId == order.OrderId));
        Assert.Equal(other, marker.CustomerId);
        var refunded = (await _host.OutboxForAsync(order.OrderId)).Single(m => m.EventType == "payment.refunded")
            .ReadAs<PaymentRefundedIntegrationEvent>();
        Assert.Equal(order.CustomerId, refunded.CustomerId);
    }

    [Fact]
    public void Cho_cong_toi_da_60_giay() => Assert.Equal(TimeSpan.FromSeconds(60), new RefundOptions().GatewayTimeout);

    [Fact]
    public async Task Controller_chuyen_du_body_cho_lenh()
    {
        var (_, payment) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        await using var scope = _host.Services.CreateAsyncScope();
        var controller = new PaymentsController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider }
            }
        };

        // Số đã hoàn mà người bấm thấy đã cũ: phải bị chặn trước khi tới cổng
        var stale = await controller.Refund(payment.Id, new RefundRequest(100_000m, "Thiếu món", 100_000m), default);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(stale).StatusCode);
        Assert.Empty(_host.Gateway().Refunds);

        var cod = await _host.CancelledPaidAsync(PaymentMethod.Cod);
        var closed = await controller.CloseCodRefund(cod.PaymentId, cod.RefundId,
            new CloseCodRequest(CodCloseOutcome.NotCollected, "Chưa thu"), default);

        Assert.Equal(StatusCodes.Status200OK, Assert.IsType<ObjectResult>(closed).StatusCode);
        Assert.Equal("Chưa thu", (await _host.RefundRowAsync(cod.RefundId)).Note);
    }
}
