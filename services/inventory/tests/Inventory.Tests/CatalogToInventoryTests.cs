using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Infrastructure.Outbox;
using BuildingBlocks.Testing;
using Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Product.Application;
using Product.Application.Categories.Commands;
using Product.Application.Products.Commands;
using Product.Infrastructure;
using Product.Infrastructure.Persistence;

namespace Inventory.Tests;

/// <summary>
/// Luồng qua hai service: tạo sản phẩm ở Catalog, event đi qua outbox và bus, Inventory nhận rồi tạo tồn kho.
/// Chạy hai kiểu: bus giả (luôn chạy) và Kafka thật (khi có ECOM_TEST_KAFKA).
/// </summary>
public sealed class CatalogToInventoryTests
{
    // Giữ khớp với Product.Api/Program.cs (ở đó handler lấy từ assembly của Api, hiện chưa có handler nào)
    private static Task<ServiceTestHost<ProductDbContext>> StartCatalogAsync(string? kafka) =>
        ServiceTestHost<ProductDbContext>.StartAsync("product", (builder, consumerGroup) =>
        {
            builder
                .AddKafkaMessaging(consumerGroup, Array.Empty<string>(), typeof(Product.Application.DependencyInjection).Assembly)
                .AddProductInfrastructure()
                .AddOutboxProcessing<ProductDbContext>();

            builder.Services.AddProductApplication();
        }, new ServiceTestHostOptions { KafkaBootstrapServers = kafka });

    private static Task<ServiceTestHost<InventoryDbContext>> StartInventoryAsync(string? kafka) =>
        InventoryTestHost.StartAsync(new ServiceTestHostOptions
        {
            KafkaBootstrapServers = kafka,
            ConfigureServices = InventoryTestHost.AddRecordingHandlers
        });

    /// <summary>Tạo danh mục và một sản phẩm qua command của Catalog. Trả về mã sản phẩm và dòng outbox của nó.</summary>
    private static async Task<(Guid ProductId, string Sku, OutboxMessage Row)> CreateProductAsync(
        ServiceTestHost<ProductDbContext> catalog, int initialStock)
    {
        var category = await catalog.SendAsync(new CreateCategoryCommand($"Danh mục {Guid.NewGuid():N}", null));
        DomainAssert.Succeeded(category);

        var sku = $"KFK-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var product = await catalog.SendAsync(new CreateProductCommand(
            sku, "Bàn phím cơ", null, 1_250_000m, "VND", category.Value.Id, null, initialStock));
        DomainAssert.Succeeded(product);

        var row = Assert.Single(await catalog.OutboxForAsync(product.Value.Id));
        Assert.Equal(("product.created", KafkaTopics.ProductEvents), (row.EventType, row.Topic));
        return (product.Value.Id, sku, row);
    }

    [Fact]
    public async Task Qua_bus_gia_san_pham_moi_o_Catalog_thanh_ton_kho_o_Inventory_va_giao_lai_khong_tao_trung()
    {
        await using var catalog = await StartCatalogAsync(kafka: null);
        await using var inventory = await StartInventoryAsync(kafka: null);
        var (productId, sku, row) = await CreateProductAsync(catalog, initialStock: 12);

        // OutboxProcessor thật của Catalog gửi đi, bus giả giữ lại
        await catalog.RunOutboxProcessorAsync();
        var message = Assert.Single(catalog.Bus.MessagesFor(productId.ToString()));
        Assert.Equal((KafkaTopics.ProductEvents, "product.created"), (message.Topic, message.EventType));

        await inventory.DeliverAsync(message);
        await inventory.DeliverAsync(message);   // broker giao lại

        var stock = await inventory.StockAsync(productId);
        Assert.Equal((sku, 12), (stock.Sku, stock.QuantityOnHand));
        Assert.Equal(1, inventory.Handled.Count(row.EventId));
        Assert.Equal(1, inventory.Inbox.DuplicatesSkipped(row.EventId));
        Assert.Single(await inventory.InboxForAsync(row.EventId));
    }

    [KafkaFact]
    public async Task Qua_Kafka_that_san_pham_moi_o_Catalog_thanh_ton_kho_o_Inventory_va_giao_lai_khong_tao_trung()
    {
        var kafka = TestKafka.BootstrapServers;
        await using var catalog = await StartCatalogAsync(kafka);
        await using var inventory = await StartInventoryAsync(kafka);
        string Problems() => $"Catalog: {catalog.Problems()}{Environment.NewLine}Inventory: {inventory.Problems()}";
        var wait = TimeSpan.FromSeconds(90);

        // KafkaTopicProvisioner tạo topic, KafkaConsumerService của Inventory vào nhóm rồi nghe
        await using var consumer = await inventory.StartKafkaConsumerAsync();
        var (productId, sku, row) = await CreateProductAsync(catalog, initialStock: 12);

        // Outbox → OutboxProcessor → KafkaProducer → broker → KafkaConsumerService → inbox → handler
        await using var processor = await catalog.StartBackgroundAsync<OutboxProcessor<ProductDbContext>>();

        await Eventually.TrueAsync(
            () => inventory.WithDbAsync(db => db.StockItems.AnyAsync(s => s.ProductId == productId)),
            "Inventory nhận product.created qua Kafka và tạo tồn kho", wait, Problems);
        await Eventually.TrueAsync(async () => (await inventory.InboxForAsync(row.EventId)).Count == 1,
            "Inventory ghi inbox cho event vừa xử lý", wait, Problems);

        var stock = await inventory.StockAsync(productId);
        Assert.Equal((sku, 12), (stock.Sku, stock.QuantityOnHand));
        var sent = Assert.Single(await catalog.OutboxForAsync(productId));
        Assert.NotNull(sent.ProcessedOnUtc);
        Assert.Equal(0, sent.RetryCount);
        Assert.Equal(inventory.ConsumerGroup, Assert.Single(await inventory.InboxForAsync(row.EventId)).ConsumerName);

        // Gửi lại đúng message đó, như khi Catalog sập sau lúc gửi mà chưa kịp đánh dấu dòng outbox
        await catalog.WithDbAsync(db => db.OutboxMessages.Where(m => m.EventId == row.EventId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ProcessedOnUtc, (DateTime?)null)));

        await Eventually.TrueAsync(() => Task.FromResult(inventory.Inbox.DuplicatesSkipped(row.EventId) >= 1),
            "Inventory nhận bản giao lại và bỏ qua nhờ inbox", wait, Problems);

        Assert.Equal(1, inventory.Handled.Count(row.EventId));
        Assert.Single(await inventory.InboxForAsync(row.EventId));
        Assert.Equal(1, await inventory.WithDbAsync(db => db.StockMovements.CountAsync(m => m.ProductId == productId)));
        Assert.Equal(12, (await inventory.StockAsync(productId)).QuantityOnHand);
    }
}
