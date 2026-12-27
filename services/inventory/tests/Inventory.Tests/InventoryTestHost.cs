using BuildingBlocks.Application.Messaging;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Testing;
using Inventory.Application;
using Inventory.Application.Stocks.Commands;
using Inventory.Domain.Entities;
using Inventory.Infrastructure;
using Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Inventory.Tests;

/// <summary>Inventory service trên một database tạm. Phần đăng ký giữ khớp với Inventory.Api/Program.cs.</summary>
public static class InventoryTestHost
{
    public static Task<ServiceTestHost<InventoryDbContext>> StartAsync(ServiceTestHostOptions? options = null) =>
        ServiceTestHost<InventoryDbContext>.StartAsync("inventory", (builder, consumerGroup) =>
        {
            builder
                .AddKafkaMessaging(
                    consumerGroupId: consumerGroup,
                    topics: new[] { KafkaTopics.ProductEvents, KafkaTopics.PaymentEvents, KafkaTopics.OrderEvents },
                    typeof(Inventory.Application.DependencyInjection).Assembly)
                .AddInventoryInfrastructure()
                .AddOutboxProcessing<InventoryDbContext>();

            builder.Services.AddInventoryApplication();
        }, options);

    /// <summary>Thêm handler chỉ đếm cho các event Inventory có nghe, để biết handler được gọi mấy lần.</summary>
    public static void AddRecordingHandlers(IServiceCollection services)
    {
        services.AddScoped<IIntegrationEventHandler<ProductCreatedIntegrationEvent>,
            RecordingHandler<ProductCreatedIntegrationEvent>>();
        services.AddScoped<IIntegrationEventHandler<PaymentSucceededIntegrationEvent>,
            RecordingHandler<PaymentSucceededIntegrationEvent>>();
        services.AddScoped<IIntegrationEventHandler<OrderCancelledIntegrationEvent>,
            RecordingHandler<OrderCancelledIntegrationEvent>>();
    }

    /// <summary>Tạo tồn kho cho một sản phẩm mới qua đúng command của service.</summary>
    public static async Task<Guid> SeedStockAsync(this ServiceTestHost<InventoryDbContext> host,
        int quantity, int reorderLevel = 0)
    {
        var productId = Guid.NewGuid();
        var result = await host.SendAsync(
            new CreateStockItemCommand(productId, $"SKU-{productId:N}", quantity, reorderLevel));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
        return productId;
    }

    public static Task<StockItem> StockAsync(this ServiceTestHost<InventoryDbContext> host, Guid productId) =>
        host.WithDbAsync(db => db.StockItems.AsNoTracking().SingleAsync(s => s.ProductId == productId));

    public static Task<Reservation?> ReservationAsync(this ServiceTestHost<InventoryDbContext> host, Guid orderId) =>
        host.WithDbAsync(db => db.Reservations.AsNoTracking().Include(r => r.Lines)
            .SingleOrDefaultAsync(r => r.OrderId == orderId));
}

/// <summary>Một host và một database riêng cho mỗi lớp test.</summary>
public class InventoryFixture : IAsyncLifetime
{
    public ServiceTestHost<InventoryDbContext> Host { get; private set; } = null!;

    protected virtual ServiceTestHostOptions Options() => new();

    public async Task InitializeAsync() => Host = await InventoryTestHost.StartAsync(Options());

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();   // null khi InitializeAsync đã lỗi
    }
}
