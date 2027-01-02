using System.Text.Json;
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

/// <summary>Hủy đơn và thu tiền tới theo mọi thứ tự (US-01, US-04, US-07).</summary>
public sealed class CancelAndCaptureTests : IClassFixture<PaymentFixture>
{
    private readonly ServiceTestHost<PaymentDbContext> _host;

    public CancelAndCaptureTests(PaymentFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetAll();
    }

    private async Task<int> RefundDueCountAsync(Guid orderId) =>
        (await _host.EventTypesAsync(orderId)).Count(t => t == "payment.refund_due");

    private async Task AssertOneDueAsync(Guid orderId, decimal amount = 350_000m)
    {
        var payment = (await _host.PaymentAsync(orderId))!;
        var refund = Assert.Single(payment.Refunds);
        Assert.Equal((amount, RefundStatus.Due, RefundSource.OrderCancelled),
            (refund.Amount.Amount, refund.Status, refund.Source));
        Assert.Equal(1, await RefundDueCountAsync(orderId));
    }

    [Fact]
    public async Task Khoan_can_hoan_va_event_mang_du_ma_don_so_tien()
    {
        var (order, payment) = await _host.PlaceAsync();

        await _host.DeliverAsync(Cancel(order, "Lý do thật của khách"));

        var saved = (await _host.PaymentAsync(order.OrderId))!;
        var refund = Assert.Single(saved.Refunds);
        Assert.Equal("Đơn đã hủy", refund.Reason);
        Assert.Null(refund.TransactionRef);
        Assert.Equal(PaymentStatus.Captured, saved.Status);
        Assert.Equal(0, saved.RefundableAmount);

        var due = (await _host.OutboxForAsync(order.OrderId)).Single(m => m.EventType == "payment.refund_due")
            .ReadAs<PaymentRefundDueIntegrationEvent>();
        Assert.Equal((refund.Id, payment.Id, order.OrderNumber, 350_000m, "VND"),
            (due.RefundId, due.PaymentId, due.OrderNumber, due.Amount, due.Currency));

        var marker = await _host.WithDbAsync(db => db.CancelledOrders.SingleAsync(o => o.OrderId == order.OrderId));
        Assert.Equal("Lý do thật của khách", marker.Reason);
    }

    [Fact]
    public async Task Huy_bao_toi_hai_lan_van_mot_khoan()
    {
        var (order, _) = await _host.PlaceAsync();

        await _host.DeliverAsync(Cancel(order));
        await _host.DeliverAsync(Cancel(order));   // EventId khác nên inbox không chặn

        await AssertOneDueAsync(order.OrderId);
    }

    [Fact]
    public async Task Tien_ve_bao_toi_hai_lan_cho_don_da_huy_van_mot_khoan()
    {
        var order = Order();
        _host.Gateway().DuringCharge = () => _host.DeliverAsync(Cancel(order));

        await _host.DeliverAsync(order);
        await _host.DeliverAsync(order with { EventId = Guid.NewGuid() });

        await AssertOneDueAsync(order.OrderId);
        Assert.Single(_host.Gateway().Charges);
    }

    [Fact]
    public async Task Thu_luu_truoc_roi_viec_huy_chen_vao_truoc_khi_doc_lai_dau_huy_van_mot_khoan()
    {
        var order = Order();
        _host.Gateway().DuringCharge = () =>
        {
            // Móc đặt lúc đang gọi cổng: lần đọc dấu hủy kế tiếp là lần sau khi đã lưu giao dịch
            _host.Hooks().BeforeNextMarkerRead(() => _host.DeliverAsync(Cancel(order)));
            return Task.CompletedTask;
        };

        await _host.DeliverAsync(order);

        await AssertOneDueAsync(order.OrderId);
    }

    [Fact]
    public async Task Giao_dich_da_co_ma_lan_truoc_chua_kip_ghi_khoan_thi_chay_lai_se_bu()
    {
        var (order, _) = await _host.PlaceAsync();
        // Như service dừng ngay sau khi lưu dấu hủy
        await _host.WithDbAsync(async db =>
        {
            db.CancelledOrders.Add(Payment.Domain.Entities.CancelledOrder.Create(
                order.OrderId, order.OrderNumber, order.CustomerId, "x", DateTime.UtcNow));
            await db.SaveChangesAsync();
        });

        await _host.DeliverAsync(order with { EventId = Guid.NewGuid() });

        await AssertOneDueAsync(order.OrderId);
    }

    [Fact]
    public async Task Cod_chua_thu_thi_giao_dich_thanh_Cancelled_khong_bao_that_bai_khong_co_khoan()
    {
        var (order, _) = await _host.PlaceAsync(PaymentMethod.Cod);

        await _host.DeliverAsync(Cancel(order));

        var saved = (await _host.PaymentAsync(order.OrderId))!;
        Assert.Equal(PaymentStatus.Cancelled, saved.Status);
        Assert.Empty(saved.Refunds);
        Assert.Empty(await _host.EventTypesAsync(order.OrderId));
    }

    [Fact]
    public async Task Thu_tien_don_cod_da_huy_bi_tu_choi_dung_cau()
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        await _host.DeliverAsync(Cancel(order));
        _host.SignInAsStaff();

        var result = await _host.SendAsync(new CapturePaymentCommand(payment.Id));

        DomainAssert.Failed(result, "payment.order_cancelled", ErrorType.Conflict);
        Assert.Equal("Đơn đã hủy nên không thu tiền được.", result.Error.Message);
        Assert.Equal(PaymentStatus.Cancelled, (await _host.PaymentAsync(order.OrderId))!.Status);
        Assert.Empty((await _host.PaymentAsync(order.OrderId))!.Refunds);
    }

    [Fact]
    public async Task Tao_thanh_toan_cho_don_da_huy_bi_tu_choi_ke_ca_khi_da_co_giao_dich_Cancelled()
    {
        var neverPaid = Order();
        await _host.DeliverAsync(Cancel(neverPaid));
        var (cod, _) = await _host.PlaceAsync(PaymentMethod.Cod);
        await _host.DeliverAsync(Cancel(cod));
        _host.SignInAsStaff();

        foreach (var order in new[] { neverPaid, cod })
        {
            var result = await _host.SendAsync(new ProcessPaymentCommand(order.OrderId, order.CustomerId, 350_000m,
                "VND", PaymentMethod.CreditCard, $"tay-{Guid.NewGuid():N}"));
            DomainAssert.Failed(result, "payment.order_cancelled", ErrorType.Conflict);
        }

        Assert.DoesNotContain(_host.Gateway().Charges, c => c.OrderId == neverPaid.OrderId || c.OrderId == cod.OrderId);
        Assert.Null(await _host.PaymentAsync(neverPaid.OrderId));
        Assert.Equal(PaymentStatus.Cancelled, (await _host.PaymentAsync(cod.OrderId))!.Status);
    }

    [Theory]
    [InlineData(PaymentMethod.CreditCard)]
    [InlineData(PaymentMethod.Cod)]
    public async Task Viec_huy_toi_truoc_don_dat_thi_khong_co_giao_dich(PaymentMethod method)
    {
        var order = Order(method);
        await _host.DeliverAsync(Cancel(order));

        await _host.DeliverAsync(order);

        Assert.Null(await _host.PaymentAsync(order.OrderId));
        Assert.DoesNotContain(_host.Gateway().Charges, c => c.OrderId == order.OrderId);
        Assert.Empty(await _host.EventTypesAsync(order.OrderId));
        Assert.Single(await _host.InboxForAsync(order.EventId));   // coi là xong, không phải lỗi
    }

    [Fact]
    public async Task Huy_va_thu_cod_cung_luc_ma_viec_huy_luu_truoc_thi_khong_co_khoan()
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        _host.SignInAsStaff();

        // Lệnh thu đọc "chưa hủy" rồi việc hủy lưu xong trước: lần lưu của lệnh thu phải gặp ghi trùng
        _host.Hooks().AfterNextMarkerRead(() => _host.DeliverAsync(Cancel(order)));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(
            () => _host.SendAsync(new CapturePaymentCommand(payment.Id)));

        var saved = (await _host.PaymentAsync(order.OrderId))!;
        Assert.Equal(PaymentStatus.Cancelled, saved.Status);
        Assert.Empty(saved.Refunds);
    }

    [Fact]
    public async Task Huy_va_thu_cod_cung_luc_ma_viec_thu_luu_truoc_thi_mot_khoan()
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        _host.SignInAsStaff();

        await _host.RunTogetherAsync(payment.Id,
            async () => DomainAssert.Succeeded(await _host.SendAsync(new CapturePaymentCommand(payment.Id))),
            () => _host.DeliverAsync(Cancel(order)));

        Assert.Equal(PaymentStatus.Captured, (await _host.PaymentAsync(order.OrderId))!.Status);
        await AssertOneDueAsync(order.OrderId);
    }

    [Fact]
    public async Task Hai_luot_xu_ly_huy_cung_luc_chi_ra_mot_khoan_va_mot_event()
    {
        var (order, payment) = await _host.PlaceAsync();

        await _host.RunTogetherAsync(payment.Id,
            () => _host.DeliverAsync(Cancel(order)),
            () => _host.DeliverAsync(Cancel(order)));

        await AssertOneDueAsync(order.OrderId);
    }

    [Fact]
    public async Task Thanh_toan_that_bai_roi_don_huy_thi_khong_co_khoan()
    {
        _host.Gateway().ChargeMode = GatewayMode.Decline;
        var (order, _) = await _host.PlaceAsync();

        await _host.DeliverAsync(Cancel(order));

        var saved = (await _host.PaymentAsync(order.OrderId))!;
        Assert.Equal(PaymentStatus.Failed, saved.Status);
        Assert.Empty(saved.Refunds);
        Assert.Equal(0, await RefundDueCountAsync(order.OrderId));
    }

    [Fact]
    public async Task Nguoi_goi_ngat_ket_noi_sau_khi_cong_da_thu_thi_giao_dich_van_duoc_luu()
    {
        using var request = new CancellationTokenSource();
        _host.Gateway().DuringCharge = () => request.CancelAsync();
        var orderId = Guid.NewGuid();

        var result = await _host.SendAsync(new ProcessPaymentCommand(orderId, Guid.NewGuid(), 350_000m, "VND",
            PaymentMethod.CreditCard, $"tay-{orderId:N}"), request.Token);

        DomainAssert.Succeeded(result);
        Assert.Equal(PaymentStatus.Captured, (await _host.PaymentAsync(orderId))!.Status);
    }

    [Fact]
    public async Task Ma_don_lay_tu_event_dat_hang_con_body_cua_api_khong_nhan()
    {
        var (order, payment) = await _host.PlaceAsync();
        Assert.Equal(order.OrderNumber, payment.OrderNumber);

        var body = JsonSerializer.Deserialize<ProcessPaymentCommand>(
            """{"orderNumber":"ORD-GIA","idempotencyKey":"k"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(body.OrderNumber);
    }

    [Fact]
    public async Task Khong_danh_dau_that_bai_duoc_giao_dich_da_huy()
    {
        var (order, payment) = await _host.PlaceAsync(PaymentMethod.Cod);
        await _host.DeliverAsync(Cancel(order));

        await Assert.ThrowsAsync<DomainException>(
            () => _host.SendAsync(new FailPaymentCommand(payment.Id, "x")));

        Assert.DoesNotContain("payment.failed", await _host.EventTypesAsync(order.OrderId));
    }
}
