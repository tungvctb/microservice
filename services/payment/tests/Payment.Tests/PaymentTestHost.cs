using BuildingBlocks.Application.Cqrs;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using BuildingBlocks.Core.Abstractions;
using Payment.Application;
using Payment.Application.Common;
using Payment.Application.Payments.Commands;
using Payment.Domain.Entities;
using Payment.Domain.Enums;
using Payment.Domain.Repositories;
using Payment.Infrastructure;
using Payment.Infrastructure.Persistence;
using Payment.Infrastructure.Persistence.Repositories;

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
                services.AddSingleton<TestHooks>();
                services.AddSingleton<TestClock>();
                services.AddSingleton<IDateTimeProvider>(sp => sp.GetRequiredService<TestClock>());
                services.AddScoped<ICancelledOrderRepository>(sp => new HookedCancelledOrders(
                    ActivatorUtilities.CreateInstance<CancelledOrderRepository>(sp),
                    sp.GetRequiredService<TestHooks>()));
                services.AddScoped<IUnitOfWork>(sp => new HookedUnitOfWork(
                    sp.GetRequiredService<PaymentDbContext>(), sp.GetRequiredService<TestHooks>()));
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

    public static TestHooks Hooks(this ServiceTestHost<PaymentDbContext> host) =>
        host.Services.GetRequiredService<TestHooks>();

    /// <summary>Đưa cổng giả, móc chèn và người dùng về mặc định, gọi ở đầu mỗi test dùng chung host.</summary>
    public static void ResetAll(this ServiceTestHost<PaymentDbContext> host)
    {
        host.ResetDoubles();
        host.Gateway().Reset();
        host.Hooks().Reset();
        host.Clock().Reset();
        host.Services.GetRequiredService<RefundOptions>().GatewayTimeout = TimeSpan.FromSeconds(60);
    }

    public static TestClock Clock(this ServiceTestHost<PaymentDbContext> host) =>
        host.Services.GetRequiredService<TestClock>();

    public static Task<Result<PaymentDto>> RefundAsync(this ServiceTestHost<PaymentDbContext> host,
        Guid paymentId, decimal amount, decimal? expected = null, string reason = "Giao thiếu một món") =>
        host.SendAsync(new RefundPaymentCommand(paymentId, amount, reason, expected));

    public static Task<Result<PaymentDto>> ApproveAsync(this ServiceTestHost<PaymentDbContext> host,
        Guid paymentId, Guid refundId) => host.SendAsync(new ApproveRefundCommand(paymentId, refundId));

    public static Task<Result<PaymentDto>> CloseCodAsync(this ServiceTestHost<PaymentDbContext> host,
        Guid paymentId, Guid refundId, CodCloseOutcome outcome, string? note = "Trả tiền mặt tại shop") =>
        host.SendAsync(new CloseCodRefundCommand(paymentId, refundId, outcome, note));

    /// <summary>Đơn đã thu tiền rồi hủy: có một khoản "cần hoàn". Người đang gọi là Manager.</summary>
    public static async Task<(OrderPlacedIntegrationEvent Order, Guid PaymentId, Guid RefundId)> CancelledPaidAsync(
        this ServiceTestHost<PaymentDbContext> host, PaymentMethod method = PaymentMethod.CreditCard)
    {
        var (order, payment) = await host.PlaceAsync(method);
        host.SignInAsStaff();
        if (method == PaymentMethod.Cod)
            DomainAssert.Succeeded(await host.SendAsync(new CapturePaymentCommand(payment.Id)));
        await host.DeliverAsync(Cancel(order));
        var refund = (await host.PaymentAsync(order.OrderId))!.Refunds.Single();
        return (order, payment.Id, refund.Id);
    }

    public static async Task<Refund> RefundRowAsync(this ServiceTestHost<PaymentDbContext> host, Guid refundId) =>
        await host.WithDbAsync(db => db.Refunds.AsNoTracking().SingleAsync(r => r.Id == refundId));

    /// <summary>Như service dừng ngay sau khi lưu "đang hoàn", trước khi có kết quả của cổng.</summary>
    public static Task StopAfterStartingAsync(this ServiceTestHost<PaymentDbContext> host, Guid paymentId,
        Guid refundId) => host.WithDbAsync(async db =>
    {
        var payment = await db.Payments.Include(p => p.Refunds).SingleAsync(p => p.Id == paymentId);
        payment.StartRefundAttempt(payment.Refunds.Single(r => r.Id == refundId), null, null, host.Clock().UtcNow);
        await db.SaveChangesAsync();
    });

    public static async Task<int> CountEventsAsync(this ServiceTestHost<PaymentDbContext> host, Guid orderId,
        string eventType) => (await host.EventTypesAsync(orderId)).Count(t => t == eventType);

    /// <summary>Gửi command với token của request, để thử trường hợp người gọi ngắt kết nối.</summary>
    public static async Task<Result<T>> SendAsync<T>(this ServiceTestHost<PaymentDbContext> host,
        ICommand<T> command, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().Send(command, ct);
    }

    /// <summary>
    /// Hai thao tác cùng đọc giao dịch rồi mới ghi, thao tác đầu ghi trước: giữ khóa dòng tới khi cả hai cùng chờ.
    /// </summary>
    public static async Task RunTogetherAsync(this ServiceTestHost<PaymentDbContext> host, Guid paymentId,
        Func<Task> first, Func<Task> second)
    {
        await using var holder = new NpgsqlConnection(host.Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
                         "SELECT 1 FROM payment.payments WHERE \"Id\" = @id FOR UPDATE", holder, transaction))
        {
            hold.Parameters.AddWithValue("id", paymentId);
            await hold.ExecuteScalarAsync();
        }

        Task WaitingAsync(int count) => Eventually.TrueAsync(
            async () => await host.Database.WaitingOnLockAsync() == count,
            $"{count} thao tác cùng chờ ghi dòng giao dịch", diagnostics: host.Problems);

        var firstRun = Task.Run(first);
        await WaitingAsync(1);
        var secondRun = Task.Run(second);
        await WaitingAsync(2);

        await transaction.CommitAsync();
        await Task.WhenAll(firstRun, secondRun);
    }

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
