using System.Reflection;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.AspNetCore.Authorization;
using Payment.Api.Controllers;
using Payment.Application.Common;
using Payment.Application.Payments.Commands;
using Payment.Application.Payments.Queries;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Ai tạo được thanh toán, ai xem được giao dịch nào. Mỗi test một database để đếm cho đúng.</summary>
public sealed class PaymentAccessTests : IAsyncLifetime
{
    private const string Denied = "Bạn không có quyền xem giao dịch này.";

    private ServiceTestHost<PaymentDbContext> _host = null!;

    public async Task InitializeAsync() => _host = await PaymentTestHost.StartAsync();

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private void SignInAs(Guid customerId)
    {
        _host.CurrentUser.Reset();
        _host.CurrentUser.UserId = customerId;
    }

    private static void AssertDenied(Result<PaymentDto> result)
    {
        DomainAssert.Failed(result, "payment.forbidden", ErrorType.Forbidden);
        Assert.Equal(Denied, result.Error.Message);
    }

    private Task<Result<PaymentDto>> ByIdAsync(Guid id) => _host.AskAsync(new GetPaymentByIdQuery(id));

    private Task<Result<PaymentDto>> ByOrderAsync(Guid orderId) => _host.AskAsync(new GetPaymentByOrderQuery(orderId));

    private async Task<IReadOnlyList<PaymentDto>> ListAsync(SearchPaymentsQuery query) =>
        (await _host.AskAsync(query)).Value.Items;

    [Fact]
    public async Task Khach_lay_danh_sach_voi_ma_nguoi_khac_van_chi_thay_cua_minh()
    {
        var (first, own) = await _host.PlaceAsync();
        var (second, _) = await _host.PlaceAsync();
        await _host.PlaceAsync();
        SignInAs(first.CustomerId);

        var page = (await _host.AskAsync(new SearchPaymentsQuery(CustomerId: second.CustomerId))).Value;

        Assert.Equal(1, page.TotalCount);
        Assert.Equal(own.Id, page.Items.Single().Id);
        Assert.Empty(await ListAsync(new SearchPaymentsQuery(OrderId: second.OrderId)));

        SignInAs(Guid.NewGuid());   // khách chưa có giao dịch nào
        Assert.Empty(await ListAsync(new SearchPaymentsQuery()));
    }

    [Fact]
    public async Task Khach_lay_khoan_can_hoan_cua_nguoi_khac_thi_danh_sach_trong()
    {
        var other = await _host.CancelledPaidAsync();
        SignInAs(Guid.NewGuid());

        Assert.Empty(await ListAsync(new SearchPaymentsQuery(
            CustomerId: other.Order.CustomerId, NeedsRefund: true)));
    }

    [Fact]
    public async Task Khach_xem_giao_dich_nguoi_khac_va_don_chua_co_giao_dich_nhan_cung_mot_cau()
    {
        var (order, payment) = await _host.PlaceAsync();
        SignInAs(Guid.NewGuid());

        var byId = await ByIdAsync(payment.Id);
        var paidOrder = await ByOrderAsync(order.OrderId);
        var emptyOrder = await ByOrderAsync(Guid.NewGuid());
        var unknownId = await ByIdAsync(Guid.NewGuid());

        AssertDenied(byId);
        AssertDenied(paidOrder);
        AssertDenied(emptyOrder);
        AssertDenied(unknownId);
        Assert.Equal(paidOrder.Error, emptyOrder.Error);
        Assert.Equal(byId.Error, unknownId.Error);
    }

    [Fact]
    public async Task Chu_giao_dich_xem_duoc_cua_minh()
    {
        var (order, payment) = await _host.PlaceAsync();
        SignInAs(order.CustomerId);

        Assert.Equal(payment.Id, (await ByIdAsync(payment.Id)).Value.Id);
        Assert.Equal(payment.Id, (await ByOrderAsync(order.OrderId)).Value.Id);
        Assert.Equal(payment.Id, (await ListAsync(new SearchPaymentsQuery())).Single().Id);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Manager")]
    public async Task Nhan_vien_xem_duoc_tat_ca_va_van_nhan_khong_tim_thay(string role)
    {
        var (order, payment) = await _host.PlaceAsync();
        await _host.PlaceAsync();
        _host.SignInAsStaff(role);

        Assert.Equal(payment.Id, (await ByIdAsync(payment.Id)).Value.Id);
        Assert.Equal(payment.Id, (await ByOrderAsync(order.OrderId)).Value.Id);
        Assert.Equal(2, (await ListAsync(new SearchPaymentsQuery())).Count);
        Assert.Single(await ListAsync(new SearchPaymentsQuery(CustomerId: order.CustomerId)));
        DomainAssert.Failed(await ByIdAsync(Guid.NewGuid()), "payment.not_found", ErrorType.NotFound);
        DomainAssert.Failed(await ByOrderAsync(Guid.NewGuid()), "payment.not_found_for_order", ErrorType.NotFound);
    }

    [Fact]
    public async Task Khong_co_ma_nguoi_dung_thi_ca_ba_truy_van_bi_tu_choi()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.CurrentUser.SignOut();

        AssertDenied(await ByIdAsync(payment.Id));
        AssertDenied(await ByOrderAsync(order.OrderId));
        DomainAssert.Failed(await _host.AskAsync(new SearchPaymentsQuery()), "payment.forbidden", ErrorType.Forbidden);
    }

    [Fact]
    public async Task He_thong_hoi_theo_don_thi_khong_can_nguoi_dang_nhap()
    {
        var (order, payment) = await _host.PlaceAsync();
        _host.CurrentUser.SignOut();

        var result = await _host.AskAsync(new GetPaymentByOrderQuery(order.OrderId, BySystem: true));

        Assert.Equal(payment.Id, result.Value.Id);
        DomainAssert.Failed(await _host.AskAsync(new GetPaymentByOrderQuery(Guid.NewGuid(), BySystem: true)),
            "payment.not_found_for_order", ErrorType.NotFound);
        // Dấu này không được có ở truy vấn lấy thẳng từ địa chỉ URL
        Assert.DoesNotContain(typeof(SearchPaymentsQuery).GetProperties(), p => p.Name == "BySystem");
    }

    [Fact]
    public async Task Giao_dich_mang_ten_khach_khac_thi_chu_giao_dich_xem_va_nhan_tien_hoan()
    {
        var order = Order();   // đơn của khách A
        var other = Guid.NewGuid();   // khách B bị nhập nhầm
        _host.SignInAsStaff();
        var payment = (await _host.SendAsync(new ProcessPaymentCommand(order.OrderId, other, 350_000m,
            "VND", PaymentMethod.CreditCard, $"tay-{order.OrderId:N}"))).Value;
        await _host.DeliverAsync(order);

        SignInAs(other);
        Assert.Equal(payment.Id, (await ByIdAsync(payment.Id)).Value.Id);
        Assert.Equal(payment.Id, (await ByOrderAsync(order.OrderId)).Value.Id);

        SignInAs(order.CustomerId);
        AssertDenied(await ByIdAsync(payment.Id));
        var mine = await ByOrderAsync(order.OrderId);
        AssertDenied(mine);
        Assert.Equal((await ByOrderAsync(Guid.NewGuid())).Error, mine.Error);

        _host.SignInAsStaff();
        Assert.Equal(payment.Id, (await ByOrderAsync(order.OrderId)).Value.Id);

        await _host.DeliverAsync(Cancel(order));
        var refund = (await _host.PaymentAsync(order.OrderId))!.Refunds.Single();
        DomainAssert.Succeeded(await _host.ApproveAsync(payment.Id, refund.Id));

        var refunded = (await _host.OutboxForAsync(order.OrderId))
            .Single(m => m.EventType == "payment.refunded").ReadAs<PaymentRefundedIntegrationEvent>();
        Assert.Equal((other, 350_000m), (refunded.CustomerId, refunded.Amount));
    }

    [Theory]
    [InlineData(nameof(PaymentsController.Search))]
    [InlineData(nameof(PaymentsController.GetById))]
    [InlineData(nameof(PaymentsController.GetByOrder))]
    public void Xem_giao_dich_phai_dang_nhap(string action) => Assert.Null(Authorize(action).Roles);

    private static AuthorizeAttribute Authorize(string action) =>
        typeof(PaymentsController).GetMethod(action)!.GetCustomAttribute<AuthorizeAttribute>()!;
}
