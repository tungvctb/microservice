using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Testing;
using Notification.Application.Notifications.Commands;
using Notification.Infrastructure.Persistence;

namespace Notification.Tests;

/// <summary>Thông báo sinh ra từ event hoàn tiền, đi qua đúng consumer của service.</summary>
public sealed class EventTests : NotificationTest
{
    private static PaymentRefundDueIntegrationEvent RefundDue(decimal amount = 350_000m, string currency = "VND") => new()
    {
        RefundId = Guid.NewGuid(),
        PaymentId = Guid.NewGuid(),
        OrderId = Guid.NewGuid(),
        OrderNumber = "ORD-20270102-123456",
        Amount = amount,
        Currency = currency
    };

    private PaymentRefundedIntegrationEvent Refunded(decimal amount = 350_000m) => new()
    {
        RefundId = Guid.NewGuid(),
        PaymentId = Guid.NewGuid(),
        OrderId = Guid.NewGuid(),
        CustomerId = Customer.Id,
        Amount = amount
    };

    [Fact]
    public async Task Khoan_can_hoan_bao_cho_Manager_co_ma_don_va_so_tien()
    {
        var @event = RefundDue();

        await Host.DeliverAsync(@event);

        var notification = Assert.Single(await Host.ListAsync(Manager));
        Assert.Equal("Có khoản cần hoàn tiền", notification.Title);
        Assert.Equal("Đơn ORD-20270102-123456 đã hủy, cần hoàn 350.000 ₫.", notification.Body);
        Assert.Equal("/payments?needsRefund=true", notification.Link);
        Assert.Equal("Manager", notification.TargetRole);
        Assert.Null(notification.RecipientId);
        Assert.Equal(@event.OrderId.ToString(), notification.Metadata["orderId"]);
        Assert.Equal(@event.RefundId.ToString(), notification.Metadata["refundId"]);
        Assert.False(notification.IsRead);
        Assert.Equal(1, await Host.UnreadAsync(Manager));

        var push = Assert.Single(Host.Realtime().Pushes);
        Assert.Equal("role:Manager", push.Target);
        Assert.Equal("Manager", push.Notification.TargetRole);
    }

    [Fact]
    public async Task Khoan_can_hoan_khong_toi_khach_va_nguoi_chi_co_vai_Admin()
    {
        await Host.DeliverAsync(RefundDue());

        foreach (var account in new[] { Customer, Account.New("Customer"), AdminOnly })
        {
            Assert.Empty(await Host.ListAsync(account));
            Assert.Equal(0, await Host.UnreadAsync(account));
        }
    }

    [Theory]
    [InlineData(1_250_000, "VND", "1.250.000 ₫")]
    [InlineData(350_000, "USD", "350.000 USD")]
    [InlineData(10.5, "USD", "10,5 USD")]
    public async Task So_tien_viet_kieu_Viet_Nam(double amount, string currency, string expected)
    {
        await Host.DeliverAsync(RefundDue((decimal)amount, currency));

        Assert.Equal($"Đơn ORD-20270102-123456 đã hủy, cần hoàn {expected}.",
            Assert.Single(await Host.ListAsync(Manager)).Body);
    }

    [Fact]
    public async Task Cau_thong_bao_dung_so_tien_cua_story()
    {
        await Host.DeliverAsync(RefundDue(250_000m));
        await Host.DeliverAsync(Refunded(350_000m));

        Assert.Equal("Đơn ORD-20270102-123456 đã hủy, cần hoàn 250.000 ₫.",
            Assert.Single(await Host.ListAsync(Manager)).Body);
        Assert.Equal("Shop đã hoàn 350.000 ₫ cho đơn hàng của bạn.", Assert.Single(await Host.ListAsync(Customer)).Body);
    }

    [Fact]
    public async Task Hoan_xong_chi_khach_cua_don_duoc_bao()
    {
        var @event = Refunded(100_000m);

        await Host.DeliverAsync(@event);

        var notification = Assert.Single(await Host.ListAsync(Customer));
        Assert.Equal("Đã hoàn tiền", notification.Title);
        Assert.Equal("Shop đã hoàn 100.000 ₫ cho đơn hàng của bạn.", notification.Body);
        Assert.Equal($"/orders/{@event.OrderId}", notification.Link);
        Assert.Null(notification.TargetRole);
        Assert.Equal(@event.OrderId.ToString(), notification.Metadata["orderId"]);
        Assert.Equal($"user:{Customer.Id}", Assert.Single(Host.Realtime().Pushes).Target);

        Assert.Empty(await Host.ListAsync(Account.New("Customer")));
        Assert.Empty(await Host.ListAsync(Manager));
    }

    [Fact]
    public async Task Message_hoan_tien_khong_co_ma_khach_thi_bo_qua()
    {
        // Đúng những trường của message khi chưa có CustomerId, RefundId, Currency
        var payload = $$"""
            {"eventId":"{{Guid.NewGuid()}}","paymentId":"{{Guid.NewGuid()}}","orderId":"{{Guid.NewGuid()}}","amount":350000,"reason":"Giao thiếu"}
            """;
        var headers = ServiceTestHost<NotificationDbContext>.ToMessage(Refunded()).Headers;

        await Host.DeliverAsync(new PublishedMessage(KafkaTopics.PaymentEvents, "don", payload, headers));

        Assert.Empty(await Host.ListAsync(Manager));
        Assert.Empty(Host.Realtime().Pushes);
        Assert.Single(Host.Inbox.Marked);
    }

    [Fact]
    public async Task Event_toi_hai_lan_chi_ra_mot_thong_bao()
    {
        var due = RefundDue();
        var refunded = Refunded();

        await Host.DeliverAsync(due);
        await Host.DeliverAsync(due);
        await Host.DeliverAsync(refunded);
        await Host.DeliverAsync(refunded);

        Assert.Single(await Host.ListAsync(Manager));
        Assert.Single(await Host.ListAsync(Customer));
        Assert.Equal(1, Host.Inbox.DuplicatesSkipped(due.EventId));
        Assert.Equal(1, Host.Inbox.DuplicatesSkipped(refunded.EventId));
    }

    [Fact]
    public async Task Hai_khoan_cua_mot_don_ra_hai_thong_bao()
    {
        var first = RefundDue(250_000m);

        await Host.DeliverAsync(first);
        await Host.DeliverAsync(first with { EventId = Guid.NewGuid(), RefundId = Guid.NewGuid(), Amount = 100_000m });

        Assert.Equal(2, (await Host.ListAsync(Manager)).Count);
    }

    [Theory]
    [InlineData(null, "all", null)]
    [InlineData("", "all", null)]
    [InlineData("   ", "all", null)]
    [InlineData(" Admin ", "role:Admin", "Admin")]
    public async Task Vai_tro_luu_va_day_giong_nhau(string? sent, string target, string? stored)
    {
        await Host.NotifyAsync(role: sent);

        Assert.Equal(target, Assert.Single(Host.Realtime().Pushes).Target);
        Assert.Equal(stored, Assert.Single(await Host.ListAsync(Both)).TargetRole);
    }

    [Fact]
    public async Task Vai_tro_dai_qua_50_ky_tu_bi_tu_choi()
    {
        var result = await Host.SendAsync(new CreateNotificationCommand(null, "Tiêu đề", "Nội dung",
            TargetRole: new string('a', 51)));

        Assert.True(result.IsFailure);
        Assert.Equal("validation.failed", result.Error.Code);
    }
}
