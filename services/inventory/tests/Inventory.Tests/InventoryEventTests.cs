using BuildingBlocks.Application.Messaging;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure.Kafka;
using BuildingBlocks.Testing;
using Inventory.Application.Reservations.Commands;
using Inventory.Domain.Enums;
using Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Inventory.Tests;

/// <summary>
/// Event từ service khác tới Inventory, đi qua đúng bước xử lý của KafkaConsumerService (tra inbox,
/// gọi handler, thử lại, DLQ, ghi inbox) trên PostgreSQL thật. Broker là thứ duy nhất không có ở đây.
/// </summary>
public sealed class InventoryEventTests : IClassFixture<InventoryEventTests.Fixture>
{
    public sealed class Fixture : InventoryFixture
    {
        protected override ServiceTestHostOptions Options() => new()
        {
            ConfigureServices = services =>
            {
                InventoryTestHost.AddRecordingHandlers(services);
                // Inventory không nghe product.price_changed: mượn event này để thử handler hay lỗi
                services.AddSingleton<FlakyHandlerState>();
                services.AddScoped<IIntegrationEventHandler<ProductPriceChangedIntegrationEvent>, FlakyHandler>();
            }
        };
    }

    public sealed class FlakyHandlerState
    {
        public int FailuresLeft;
        public int Calls;
    }

    private sealed class FlakyHandler(FlakyHandlerState state) : IIntegrationEventHandler<ProductPriceChangedIntegrationEvent>
    {
        public Task HandleAsync(ProductPriceChangedIntegrationEvent @event, CancellationToken ct)
        {
            Interlocked.Increment(ref state.Calls);
            if (Interlocked.Decrement(ref state.FailuresLeft) >= 0)
                throw new InvalidOperationException("Handler giả đang lỗi");
            return Task.CompletedTask;
        }
    }

    private readonly ServiceTestHost<InventoryDbContext> _host;
    private readonly FlakyHandlerState _flaky;

    public InventoryEventTests(Fixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
        _flaky = _host.Services.GetRequiredService<FlakyHandlerState>();
        _flaky.FailuresLeft = 0;
        _flaky.Calls = 0;
    }

    private static ProductCreatedIntegrationEvent ProductCreated(int initialStock = 12) => new()
    {
        ProductId = Guid.NewGuid(),
        Sku = $"NEW-{Guid.NewGuid():N}"[..16].ToUpperInvariant(),
        Name = "Sản phẩm mới",
        Price = 100_000m,
        CategoryId = Guid.NewGuid(),
        InitialStock = initialStock
    };

    private async Task<Guid> ReserveAsync(Guid productId, int quantity)
    {
        var orderId = Guid.NewGuid();
        var result = await _host.SendAsync(new ReserveStockCommand(orderId,
            new[] { new ReserveLineInput(productId, quantity) }));
        Assert.True(result.Value.Success);
        return orderId;
    }

    [Fact]
    public async Task San_pham_moi_o_catalog_thi_tu_co_ban_ghi_ton_kho()
    {
        var created = ProductCreated(initialStock: 12);

        await _host.DeliverAsync(created);

        var stock = await _host.StockAsync(created.ProductId);
        Assert.Equal((created.Sku, 12, 0, 10), (stock.Sku, stock.QuantityOnHand, stock.QuantityReserved, stock.ReorderLevel));
        Assert.Equal(1, await _host.WithDbAsync(db => db.StockMovements.CountAsync(m =>
            m.ProductId == created.ProductId && m.Type == StockMovementType.Inbound && m.Quantity == 12)));

        var inbox = Assert.Single(await _host.InboxForAsync(created.EventId));
        Assert.Equal((_host.ConsumerGroup, "product.created"), (inbox.ConsumerName, inbox.EventType));
    }

    [Fact]
    public async Task Nhan_cung_mot_event_hai_lan_chi_xu_ly_mot_lan()
    {
        var created = ProductCreated();

        await _host.DeliverAsync(created);
        await _host.DeliverAsync(created);   // Kafka giao lại (at-least-once)

        Assert.Equal(1, _host.Handled.Count(created.EventId));
        Assert.Equal(1, _host.Inbox.DuplicatesSkipped(created.EventId));
        Assert.Single(await _host.InboxForAsync(created.EventId));
        Assert.Equal(1, await _host.WithDbAsync(db => db.StockItems.CountAsync(s => s.ProductId == created.ProductId)));
        Assert.Equal(1, await _host.WithDbAsync(db => db.StockMovements.CountAsync(m => m.ProductId == created.ProductId)));
    }

    [Fact]
    public async Task Hai_event_khac_ma_cho_cung_san_pham_khong_tao_hai_ban_ghi_ton()
    {
        var first = ProductCreated(initialStock: 5);
        var second = first with { EventId = Guid.NewGuid(), InitialStock = 99 };

        await _host.DeliverAsync(first);
        await _host.DeliverAsync(second);

        // Event thứ hai có mã khác nên inbox không chặn; handler tự nhận ra tồn kho đã có
        Assert.Equal(1, _host.Handled.Count(second.EventId));
        Assert.Equal(5, (await _host.StockAsync(first.ProductId)).QuantityOnHand);
        Assert.Single(await _host.InboxForAsync(second.EventId));
    }

    [Fact]
    public async Task Don_bi_huy_thi_nha_hang_da_giu()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync(productId, 4);
        var cancelled = new OrderCancelledIntegrationEvent
        {
            OrderId = orderId, OrderNumber = "ORD-TEST", CustomerId = Guid.NewGuid(), Reason = "Thanh toán thất bại"
        };

        await _host.DeliverAsync(cancelled);
        await _host.DeliverAsync(cancelled);

        var stock = await _host.StockAsync(productId);
        Assert.Equal((10, 0), (stock.QuantityOnHand, stock.QuantityReserved));
        var reservation = await _host.ReservationAsync(orderId);
        Assert.Equal((ReservationStatus.Cancelled, "Thanh toán thất bại"), (reservation!.Status, reservation.Note));
        Assert.Equal(1, _host.Handled.Count(cancelled.EventId));
    }

    [Fact]
    public async Task Don_bi_huy_khi_chua_tung_giu_cho_van_coi_la_xu_ly_xong()
    {
        var cancelled = new OrderCancelledIntegrationEvent
        {
            OrderId = Guid.NewGuid(), OrderNumber = "ORD-TEST", CustomerId = Guid.NewGuid(), Reason = "Khách hủy"
        };

        await _host.DeliverAsync(cancelled);

        Assert.Single(await _host.InboxForAsync(cancelled.EventId));
        Assert.DoesNotContain(_host.Bus.Messages, m => m.Topic.EndsWith(".dlq") && m.Key == cancelled.AggregateId);
    }

    [Fact]
    public async Task Thanh_toan_thanh_cong_thi_chot_giu_cho_va_tru_kho_that()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = await ReserveAsync(productId, 4);
        var paid = new PaymentSucceededIntegrationEvent
        {
            PaymentId = Guid.NewGuid(), OrderId = orderId, CustomerId = Guid.NewGuid(), Amount = 400_000m, TransactionRef = "TX-1"
        };

        await _host.DeliverAsync(paid);
        await _host.DeliverAsync(paid);

        var stock = await _host.StockAsync(productId);
        Assert.Equal((6, 0), (stock.QuantityOnHand, stock.QuantityReserved));
        Assert.Equal(ReservationStatus.Committed, (await _host.ReservationAsync(orderId))!.Status);
        Assert.Equal(1, _host.Handled.Count(paid.EventId));
    }

    [Fact]
    public async Task Event_khong_co_handler_o_service_nay_thi_khong_ghi_inbox()
    {
        var placed = new OrderPlacedIntegrationEvent { OrderId = Guid.NewGuid(), OrderNumber = "ORD-TEST" };

        await _host.DeliverAsync(placed);

        Assert.Empty(await _host.InboxForAsync(placed.EventId));
        Assert.DoesNotContain(_host.Inbox.Marked, id => id == placed.EventId);
    }

    [Fact]
    public async Task Message_thieu_header_hoac_loai_la_bi_bo_qua_khong_lam_hong_consumer()
    {
        var created = ProductCreated();
        var message = ServiceTestHost<InventoryDbContext>.ToMessage(created);

        await _host.DeliverAsync(message with { Headers = new Dictionary<string, string>() });
        await _host.DeliverAsync(message with
        {
            Headers = new Dictionary<string, string> { [KafkaProducer.EventTypeHeader] = "product.khong_co_that" }
        });

        Assert.Empty(await _host.InboxForAsync(created.EventId));
        Assert.Equal(0, await _host.WithDbAsync(db => db.StockItems.CountAsync(s => s.ProductId == created.ProductId)));
    }

    [Fact]
    public async Task Handler_loi_hai_lan_roi_duoc_thi_thu_lai_va_ghi_inbox()
    {
        var changed = new ProductPriceChangedIntegrationEvent { ProductId = Guid.NewGuid(), Sku = "A", OldPrice = 1, NewPrice = 2 };
        _flaky.FailuresLeft = 2;

        await _host.DeliverAsync(changed);

        Assert.Equal(3, _flaky.Calls);
        Assert.Single(await _host.InboxForAsync(changed.EventId));
        Assert.DoesNotContain(_host.Bus.Messages, m => m.Key == changed.AggregateId);
    }

    [Fact]
    public async Task Handler_loi_mai_thi_sau_ba_lan_vao_DLQ_va_khong_ghi_inbox()
    {
        var changed = new ProductPriceChangedIntegrationEvent { ProductId = Guid.NewGuid(), Sku = "A", OldPrice = 1, NewPrice = 2 };
        var original = ServiceTestHost<InventoryDbContext>.ToMessage(changed);
        _flaky.FailuresLeft = int.MaxValue;

        await _host.DeliverAsync(original);

        Assert.Equal(3, _flaky.Calls);   // Kafka:MaxRetryAttempts mặc định là 3
        Assert.Empty(await _host.InboxForAsync(changed.EventId));

        var dead = Assert.Single(_host.Bus.MessagesFor(changed.AggregateId));
        Assert.Equal(KafkaTopics.DeadLetterFor(KafkaTopics.ProductEvents), dead.Topic);
        Assert.Equal(original.Payload, dead.Payload);
        Assert.Equal("product.price_changed", dead.EventType);
        Assert.Equal("Handler giả đang lỗi", dead.Headers["dlq-reason"]);
        Assert.Equal(KafkaTopics.ProductEvents, dead.Headers["dlq-source-topic"]);
    }
}
