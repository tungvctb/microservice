using System.Reflection;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Testing;
using Microsoft.AspNetCore.Authorization;
using Payment.Api.Controllers;
using Payment.Application.Payments.Commands;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Tiền thu tay lệch với đơn: ai được tạo, và hủy đơn thì hoàn đúng cái đã thu.</summary>
public sealed class PaymentMismatchTests : IAsyncLifetime
{
    private ServiceTestHost<PaymentDbContext> _host = null!;

    public async Task InitializeAsync() => _host = await PaymentTestHost.StartAsync();

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Theory]
    [InlineData(300_000, "VND")]
    [InlineData(350_000, "USD")]
    public async Task Huy_don_da_thu_lech_thi_khoan_can_hoan_dung_so_va_loai_tien_da_thu(int amount, string currency)
    {
        var order = Order();
        _host.SignInAsStaff();
        DomainAssert.Succeeded(await _host.SendAsync(new ProcessPaymentCommand(order.OrderId, order.CustomerId,
            amount, currency, PaymentMethod.CreditCard, $"tay-{order.OrderId:N}")));

        await _host.DeliverAsync(Cancel(order));

        var refund = (await _host.PaymentAsync(order.OrderId))!.Refunds.Single();
        Assert.Equal(((decimal)amount, currency), (refund.Amount.Amount, refund.Amount.Currency));
        var due = (await _host.OutboxForAsync(order.OrderId))
            .Single(m => m.EventType == "payment.refund_due").ReadAs<PaymentRefundDueIntegrationEvent>();
        Assert.Equal(((decimal)amount, currency), (due.Amount, due.Currency));
    }

    [Fact]
    public void Chi_Admin_va_Manager_tao_duoc_thanh_toan() =>
        Assert.Equal("Admin,Manager", typeof(PaymentsController).GetMethod(nameof(PaymentsController.Process))!
            .GetCustomAttribute<AuthorizeAttribute>()!.Roles);
}
