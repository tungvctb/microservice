using System.Reflection;
using BuildingBlocks.Testing;
using Microsoft.AspNetCore.Authorization;
using Payment.Api.Controllers;
using Payment.Application.Payments.Commands;
using Payment.Application.Payments.Queries;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Bộ lọc "Cần hoàn tiền" và những gì mỗi người được thấy. Mỗi test một database để đếm cho đúng.</summary>
public sealed class PaymentViewTests : IAsyncLifetime
{
    private ServiceTestHost<PaymentDbContext> _host = null!;

    public async Task InitializeAsync() => _host = await PaymentTestHost.StartAsync();

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task Loc_can_hoan_chi_lay_giao_dich_con_khoan_chua_xu_ly_xong()
    {
        var expected = new List<Guid>();

        var due = await _host.CancelledPaidAsync();
        expected.Add(due.PaymentId);

        var processing = await _host.CancelledPaidAsync();
        await _host.StopAfterStartingAsync(processing.PaymentId, processing.RefundId);
        expected.Add(processing.PaymentId);

        var unconfirmed = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = GatewayMode.ConnectionLost;
        await _host.ApproveAsync(unconfirmed.PaymentId, unconfirmed.RefundId);
        expected.Add(unconfirmed.PaymentId);

        var declined = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        await _host.ApproveAsync(declined.PaymentId, declined.RefundId);
        expected.Add(declined.PaymentId);

        _host.Gateway().RefundMode = GatewayMode.Succeed;
        var done = await _host.CancelledPaidAsync();
        await _host.ApproveAsync(done.PaymentId, done.RefundId);

        _host.Gateway().RefundMode = GatewayMode.Decline;
        var (_, manualDeclined) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        await _host.RefundAsync(manualDeclined.Id, 100_000m);

        var (order, earlierDeclined) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        await _host.RefundAsync(earlierDeclined.Id, 100_000m);
        await _host.DeliverAsync(Cancel(order));
        _host.Gateway().RefundMode = GatewayMode.Succeed;
        var owed = (await _host.PaymentAsync(order.OrderId))!.Refunds.Single(r => r.Status == RefundStatus.Due);
        await _host.ApproveAsync(earlierDeclined.Id, owed.Id);

        var all = (await _host.AskAsync(new SearchPaymentsQuery())).Value;
        var filtered = (await _host.AskAsync(new SearchPaymentsQuery(NeedsRefund: true))).Value;
        var count = (await _host.AskAsync(new SearchPaymentsQuery(NeedsRefund: true, PageSize: 1))).Value;

        Assert.Equal(7, all.TotalCount);
        Assert.Equal(expected.Order(), filtered.Items.Select(p => p.Id).Order());
        Assert.Equal((4, 1), (count.TotalCount, count.Items.Count));
        Assert.Equal(FakePaymentGateway.DeclineReason,
            filtered.Items.Single(p => p.Id == declined.PaymentId).Refunds.Single().FailureReason);
    }

    [Fact]
    public async Task Khach_khong_thay_ghi_chu_ly_do_loi_ma_don_va_khong_co_nut()
    {
        var cod = await _host.CancelledPaidAsync(PaymentMethod.Cod);
        await _host.CloseCodAsync(cod.PaymentId, cod.RefundId, CodCloseOutcome.ReturnedToCustomer);
        var declined = await _host.CancelledPaidAsync();
        _host.Gateway().RefundMode = GatewayMode.Decline;
        await _host.ApproveAsync(declined.PaymentId, declined.RefundId);
        var codDue = await _host.CancelledPaidAsync(PaymentMethod.Cod);
        var (_, manual) = await _host.PlaceAsync();
        _host.SignInAsStaff();
        await _host.RefundAsync(manual.Id, 100_000m);

        async Task<Dictionary<Guid, Application.Common.PaymentDto>> ReadAsync(
            Dictionary<Guid, Application.Common.PaymentDto>? asOwner = null)
        {
            var result = new Dictionary<Guid, Application.Common.PaymentDto>();
            foreach (var id in new[] { cod.PaymentId, declined.PaymentId, codDue.PaymentId, manual.Id })
            {
                if (asOwner is not null) _host.CurrentUser.UserId = asOwner[id].CustomerId;
                result[id] = (await _host.AskAsync(new GetPaymentByIdQuery(id))).Value;
            }
            return result;
        }

        var asManager = await ReadAsync();
        _host.CurrentUser.Reset();   // khách
        var asCustomer = await ReadAsync(asOwner: asManager);

        Assert.All(asCustomer.Values, p =>
        {
            Assert.Null(p.OrderNumber);
            Assert.All(p.Refunds, r =>
            {
                Assert.Null(r.Note);
                Assert.Null(r.FailureReason);
                Assert.False(r.CanApprove);
                Assert.False(r.CanCloseCod);
            });
        });
        Assert.Equal("Giao thiếu một món", asCustomer[manual.Id].Refunds.Single().Reason);
        Assert.Equal("Trả tiền mặt tại shop", asManager[cod.PaymentId].Refunds.Single().Note);
        Assert.Equal(FakePaymentGateway.DeclineReason, asManager[declined.PaymentId].Refunds.Single().FailureReason);
        Assert.True(asManager[declined.PaymentId].Refunds.Single().CanApprove);
        Assert.Equal((false, true), (asManager[codDue.PaymentId].Refunds.Single().CanApprove,
            asManager[codDue.PaymentId].Refunds.Single().CanCloseCod));
        Assert.Equal(cod.Order.OrderNumber, asManager[cod.PaymentId].OrderNumber);
        // Người duyệt không có trong dữ liệu trả ra cho ai cả
        Assert.DoesNotContain(typeof(Application.Common.RefundDto).GetProperties(),
            p => p.Name.StartsWith("ApprovedBy"));
    }

    [Fact]
    public async Task Giao_dich_tao_tay_khong_co_ma_don_thi_lay_o_dau_don_huy()
    {
        _host.SignInAsStaff();
        var order = Order();
        var created = await _host.SendAsync(new ProcessPaymentCommand(order.OrderId, order.CustomerId, 350_000m,
            "VND", PaymentMethod.CreditCard, $"tay-{order.OrderId:N}"));
        Assert.Null(created.Value.OrderNumber);

        await _host.DeliverAsync(Cancel(order));

        var dto = (await _host.AskAsync(new GetPaymentByOrderQuery(order.OrderId))).Value;
        Assert.Equal(order.OrderNumber, dto.OrderNumber);
    }

    [Theory]
    [InlineData(nameof(PaymentsController.ApproveRefund))]
    [InlineData(nameof(PaymentsController.CloseCodRefund))]
    [InlineData(nameof(PaymentsController.Refund))]
    [InlineData(nameof(PaymentsController.Capture))]
    public void Chi_Admin_va_Manager_goi_duoc(string action) =>
        Assert.Equal("Admin,Manager",
            typeof(PaymentsController).GetMethod(action)!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
}
