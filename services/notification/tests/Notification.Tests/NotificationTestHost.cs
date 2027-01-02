using System.Collections.Concurrent;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Testing;
using Microsoft.Extensions.DependencyInjection;
using Notification.Application;
using Notification.Application.Abstractions;
using Notification.Application.Common;
using Notification.Application.Notifications.Commands;
using Notification.Application.Notifications.Queries;
using Notification.Infrastructure;
using Notification.Infrastructure.Persistence;

namespace Notification.Tests;

/// <summary>Một lần đẩy realtime: gửi cho ai ("user:...", "role:...", "all") và thông báo nào.</summary>
public sealed record Push(string Target, NotificationDto Notification);

/// <summary>Thay cho SignalRPublisher: bản thật cần Redis, ở đây chỉ ghi lại.</summary>
public sealed class FakeRealtimePublisher : IRealtimePublisher
{
    private readonly ConcurrentQueue<Push> _pushes = new();
    private readonly ConcurrentQueue<(Guid UserId, int Count)> _counts = new();

    public IReadOnlyList<Push> Pushes => _pushes.ToArray();
    public IReadOnlyList<(Guid UserId, int Count)> UnreadCounts => _counts.ToArray();

    public Task PushToUserAsync(Guid userId, NotificationDto notification, CancellationToken ct = default) =>
        Record($"user:{userId}", notification);

    public Task PushToRoleAsync(string role, NotificationDto notification, CancellationToken ct = default) =>
        Record($"role:{role}", notification);

    public Task BroadcastAsync(NotificationDto notification, CancellationToken ct = default) =>
        Record("all", notification);

    public Task PushUnreadCountAsync(Guid userId, int unreadCount, CancellationToken ct = default)
    {
        _counts.Enqueue((userId, unreadCount));
        return Task.CompletedTask;
    }

    private Task Record(string target, NotificationDto notification)
    {
        _pushes.Enqueue(new Push(target, notification));
        return Task.CompletedTask;
    }
}

/// <summary>Một tài khoản: mã người dùng và các vai trò có trong token.</summary>
public sealed record Account(Guid Id, string[] Roles)
{
    public static Account New(params string[] roles) => new(Guid.NewGuid(), roles);
}

/// <summary>Notification service trên một database tạm. Phần đăng ký giữ khớp với Notification.Api/Program.cs.</summary>
public static class NotificationTestHost
{
    public static Task<ServiceTestHost<NotificationDbContext>> StartAsync()
    {
        var options = new ServiceTestHostOptions
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<FakeRealtimePublisher>();
                services.AddSingleton<IRealtimePublisher>(sp => sp.GetRequiredService<FakeRealtimePublisher>());
            }
        };

        return ServiceTestHost<NotificationDbContext>.StartAsync("notification", (builder, consumerGroup) =>
        {
            builder
                .AddKafkaMessaging(
                    consumerGroupId: consumerGroup,
                    topics: new[]
                    {
                        KafkaTopics.OrderEvents,
                        KafkaTopics.PaymentEvents,
                        KafkaTopics.InventoryEvents,
                        KafkaTopics.NotificationCommands
                    },
                    typeof(Notification.Application.DependencyInjection).Assembly)
                .AddNotificationInfrastructure()
                .AddOutboxProcessing<NotificationDbContext>();

            builder.Services.AddNotificationApplication();
        }, options);
    }

    public static FakeRealtimePublisher Realtime(this ServiceTestHost<NotificationDbContext> host) =>
        host.Services.GetRequiredService<FakeRealtimePublisher>();

    public static void SignInAs(this ServiceTestHost<NotificationDbContext> host, Account account)
    {
        host.CurrentUser.UserId = account.Id;
        host.CurrentUser.Roles = account.Roles;
    }

    public static async Task<NotificationDto> NotifyAsync(this ServiceTestHost<NotificationDbContext> host,
        Guid? recipientId = null, string? role = null, string title = "Thông báo")
    {
        var result = await host.SendAsync(new CreateNotificationCommand(recipientId, title, "Nội dung", TargetRole: role));
        DomainAssert.Succeeded(result);
        return result.Value;
    }

    public static async Task<IReadOnlyList<NotificationDto>> ListAsync(
        this ServiceTestHost<NotificationDbContext> host, Account account)
    {
        host.SignInAs(account);
        var result = await host.AskAsync(new GetMyNotificationsQuery(PageSize: 50));
        DomainAssert.Succeeded(result);
        return result.Value.Items;
    }

    public static async Task<int> UnreadAsync(this ServiceTestHost<NotificationDbContext> host, Account account)
    {
        host.SignInAs(account);
        var result = await host.AskAsync(new GetUnreadCountQuery());
        DomainAssert.Succeeded(result);
        return result.Value;
    }
}

/// <summary>Mỗi test một host và một database: thông báo gửi mọi người của test này không lọt sang test khác.</summary>
public abstract class NotificationTest : IAsyncLifetime
{
    protected ServiceTestHost<NotificationDbContext> Host { get; private set; } = null!;

    protected readonly Account Customer = Account.New("Customer");
    protected readonly Account AdminOnly = Account.New("Admin");
    protected readonly Account Manager = Account.New("Manager");
    protected readonly Account Both = Account.New("Admin", "Manager");

    public async Task InitializeAsync() => Host = await NotificationTestHost.StartAsync();

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();   // null khi InitializeAsync đã lỗi
    }
}
