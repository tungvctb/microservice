using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application;
using Payment.Domain.Entities;
using Payment.Domain.Enums;
using Payment.Domain.Repositories;
using Payment.Infrastructure;
using Payment.Infrastructure.Persistence;

namespace Payment.Tests;

/// <summary>
/// Payment service trên một database tạm. Phần đăng ký giữ khớp với Payment.Api/Program.cs;
/// cổng thanh toán giả lập được thay bằng cổng của test.
/// </summary>
public static class PaymentTestHost
{
    public static Task<ServiceTestHost<PaymentDbContext>> StartAsync(Action<IServiceCollection>? configure = null)
    {
        var options = new ServiceTestHostOptions
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<FakePaymentGateway>();
                services.AddSingleton<IPaymentGateway>(sp => sp.GetRequiredService<FakePaymentGateway>());
                configure?.Invoke(services);
            }
        };

        return ServiceTestHost<PaymentDbContext>.StartAsync("payment", (builder, consumerGroup) =>
        {
            builder
                .AddKafkaMessaging(
                    consumerGroupId: consumerGroup,
                    topics: new[] { KafkaTopics.OrderEvents },
                    typeof(Payment.Application.DependencyInjection).Assembly)
                .AddPaymentInfrastructure()
                .AddOutboxProcessing<PaymentDbContext>();

            builder.Services.AddPaymentApplication();
        }, options);
    }

    public static FakePaymentGateway Gateway(this ServiceTestHost<PaymentDbContext> host) =>
        host.Services.GetRequiredService<FakePaymentGateway>();

    public static void SignInAsStaff(this ServiceTestHost<PaymentDbContext> host, string role = "Manager")
    {
        host.CurrentUser.UserId = Guid.NewGuid();
        host.CurrentUser.Email = "quanly@test.local";
        host.CurrentUser.Roles = new[] { role };
    }

    public static OrderPlacedIntegrationEvent Order(PaymentMethod method = PaymentMethod.CreditCard,
        decimal amount = 350_000m) => new()
    {
        OrderId = Guid.NewGuid(),
        OrderNumber = $"ORD-20270102-{Random.Shared.Next(100000, 999999)}",
        CustomerId = Guid.NewGuid(),
        CustomerEmail = "khach@test.local",
        TotalAmount = amount,
        PaymentMethod = method.ToString()
    };

    public static OrderCancelledIntegrationEvent Cancel(OrderPlacedIntegrationEvent order,
        string reason = "Khách đổi ý") => new()
    {
        OrderId = order.OrderId,
        OrderNumber = order.OrderNumber,
        CustomerId = order.CustomerId,
        Reason = reason
    };

    public static Task<PaymentTransaction?> PaymentAsync(this ServiceTestHost<PaymentDbContext> host, Guid orderId) =>
        host.WithDbAsync(db => db.Payments.AsNoTracking().Include(p => p.Refunds)
            .SingleOrDefaultAsync(p => p.OrderId == orderId));

    /// <summary>Đơn đã đặt và payment-service đã xử lý: thẻ thì đã thu, COD thì mới giữ.</summary>
    public static async Task<(OrderPlacedIntegrationEvent Order, PaymentTransaction Payment)> PlaceAsync(
        this ServiceTestHost<PaymentDbContext> host, PaymentMethod method = PaymentMethod.CreditCard,
        decimal amount = 350_000m)
    {
        var order = Order(method, amount);
        await host.DeliverAsync(order);
        return (order, (await host.PaymentAsync(order.OrderId))!);
    }

    public static async Task<IReadOnlyList<string>> EventTypesAsync(this ServiceTestHost<PaymentDbContext> host,
        Guid orderId) => (await host.OutboxForAsync(orderId)).Select(m => m.EventType).ToList();
}

/// <summary>Một host và một database riêng cho mỗi lớp test.</summary>
public sealed class PaymentFixture : IAsyncLifetime
{
    public ServiceTestHost<PaymentDbContext> Host { get; private set; } = null!;

    public async Task InitializeAsync() => Host = await PaymentTestHost.StartAsync();

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();   // null khi InitializeAsync đã lỗi
    }
}
