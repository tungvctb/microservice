using System.Collections.Concurrent;
using BuildingBlocks.Application.Messaging;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Order.Application;
using Order.Application.Abstractions;
using Order.Application.Common;
using Order.Application.Orders.Commands;
using Order.Domain.Entities;
using Order.Domain.Enums;
using Order.Infrastructure;
using Order.Infrastructure.Persistence;

namespace Order.Tests;

/// <summary>
/// Thay cho CatalogGrpcGateway: danh mục sản phẩm trong bộ nhớ. Gateway thật đổi lỗi gRPC thành
/// InvalidOperationException, nên muốn thử "Catalog lỗi" thì đặt <see cref="Failure"/> bằng lỗi kiểu đó.
/// </summary>
public sealed class FakeCatalogGateway : ICatalogGateway
{
    private readonly ConcurrentDictionary<Guid, PricedLineDto> _products = new();
    private readonly ConcurrentQueue<IReadOnlyList<(Guid ProductId, int Quantity)>> _calls = new();

    public Exception? Failure { get; set; }
    public IReadOnlyList<IReadOnlyList<(Guid ProductId, int Quantity)>> Calls => _calls.ToArray();

    public Guid AddProduct(decimal unitPrice, string? sku = null, string name = "Sản phẩm test", string currency = "VND")
    {
        var id = Guid.NewGuid();
        _products[id] = new PricedLineDto(id, sku ?? $"SKU-{id:N}"[..12].ToUpperInvariant(), name, 0, unitPrice, currency);
        return id;
    }

    public Task<CatalogValidationResult> ValidateAndPriceAsync(
        IReadOnlyList<(Guid ProductId, int Quantity)> lines, CancellationToken ct = default)
    {
        _calls.Enqueue(lines.ToList());
        if (Failure is not null) throw Failure;

        var errors = new List<string>();
        var priced = new List<PricedLineDto>();

        foreach (var (productId, quantity) in lines)
        {
            if (_products.TryGetValue(productId, out var product)) priced.Add(product with { Quantity = quantity });
            else errors.Add($"Sản phẩm {productId} không tồn tại.");
        }

        return Task.FromResult(new CatalogValidationResult(errors.Count == 0, errors, priced));
    }
}

/// <summary>Thay cho InventoryGrpcGateway: kho trong bộ nhớ, giữ chỗ tất cả hoặc không gì cả như kho thật.</summary>
public sealed class FakeInventoryGateway : IInventoryGateway
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, int> _available = new();
    private readonly Dictionary<Guid, (Guid ReservationId, List<(Guid ProductId, int Quantity)> Lines)> _reservations = new();
    private readonly List<(Guid OrderId, int TtlSeconds)> _reserveCalls = new();
    private readonly List<Guid> _released = new();

    public Exception? Failure { get; set; }

    public IReadOnlyList<(Guid OrderId, int TtlSeconds)> ReserveCalls { get { lock (_gate) return _reserveCalls.ToArray(); } }
    public IReadOnlyList<Guid> Released { get { lock (_gate) return _released.ToArray(); } }

    public void SetStock(Guid productId, int available) { lock (_gate) _available[productId] = available; }
    public int Available(Guid productId) { lock (_gate) return _available.GetValueOrDefault(productId); }
    public Guid? ReservationOf(Guid orderId) { lock (_gate) return _reservations.TryGetValue(orderId, out var r) ? r.ReservationId : null; }

    public Task<ReserveResult> ReserveAsync(Guid orderId, IReadOnlyList<(Guid ProductId, int Quantity)> lines,
        int ttlSeconds, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _reserveCalls.Add((orderId, ttlSeconds));
            if (Failure is not null) throw Failure;

            var insufficient = lines
                .Where(l => _available.GetValueOrDefault(l.ProductId) < l.Quantity)
                .Select(l => new InsufficientLineDto(l.ProductId, l.Quantity, _available.GetValueOrDefault(l.ProductId)))
                .ToList();

            if (insufficient.Count > 0)
                return Task.FromResult(new ReserveResult(false, null, "Không đủ hàng.", insufficient));

            foreach (var (productId, quantity) in lines) _available[productId] -= quantity;

            var reservationId = Guid.NewGuid();
            _reservations[orderId] = (reservationId, lines.ToList());
            return Task.FromResult(new ReserveResult(true, reservationId, "Giữ chỗ thành công.",
                Array.Empty<InsufficientLineDto>()));
        }
    }

    public Task<bool> ReleaseAsync(Guid orderId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _released.Add(orderId);
            if (!_reservations.Remove(orderId, out var reservation)) return Task.FromResult(false);

            foreach (var (productId, quantity) in reservation.Lines) _available[productId] += quantity;
            return Task.FromResult(true);
        }
    }

    public Task<bool> CommitAsync(Guid orderId, CancellationToken ct = default) => Task.FromResult(true);
}

/// <summary>
/// Order service trên một database tạm. Phần đăng ký giữ khớp với Order.Api/Program.cs;
/// hai cổng gRPC sang Catalog và Inventory được thay bằng bản trong bộ nhớ.
/// </summary>
public static class OrderTestHost
{
    public static Task<ServiceTestHost<OrderDbContext>> StartAsync(Action<ServiceTestHostOptions>? configure = null,
        TimeProvider? clock = null)
    {
        var options = new ServiceTestHostOptions
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<FakeCatalogGateway>();
                services.AddScoped<ICatalogGateway>(sp => sp.GetRequiredService<FakeCatalogGateway>());
                services.AddSingleton<FakeInventoryGateway>();
                services.AddScoped<IInventoryGateway>(sp => sp.GetRequiredService<FakeInventoryGateway>());

                // Handler chỉ đếm, cạnh handler thật, để biết consumer gọi handler mấy lần
                services.AddScoped<IIntegrationEventHandler<PaymentSucceededIntegrationEvent>,
                    RecordingHandler<PaymentSucceededIntegrationEvent>>();
                services.AddScoped<IIntegrationEventHandler<PaymentFailedIntegrationEvent>,
                    RecordingHandler<PaymentFailedIntegrationEvent>>();

                if (clock is not null) services.AddSingleton(clock);
            }
        };

        // AddOrderInfrastructure đòi có địa chỉ gRPC dù test không gọi tới. Cổng 9 không ai nghe.
        options.Settings["GrpcClients:Product"] = "http://127.0.0.1:9";
        options.Settings["GrpcClients:Inventory"] = "http://127.0.0.1:9";
        configure?.Invoke(options);

        return ServiceTestHost<OrderDbContext>.StartAsync("order", (builder, consumerGroup) =>
        {
            builder
                .AddKafkaMessaging(
                    consumerGroupId: consumerGroup,
                    topics: new[] { KafkaTopics.PaymentEvents },
                    typeof(Order.Application.DependencyInjection).Assembly)
                .AddOrderInfrastructure()
                .AddOutboxProcessing<OrderDbContext>();

            builder.Services.AddOrderApplication();
        }, options);
    }

    public static FakeCatalogGateway Catalog(this ServiceTestHost<OrderDbContext> host) =>
        host.Services.GetRequiredService<FakeCatalogGateway>();

    public static FakeInventoryGateway Inventory(this ServiceTestHost<OrderDbContext> host) =>
        host.Services.GetRequiredService<FakeInventoryGateway>();

    public static PlaceOrderCommand PlaceOrderCommand(params (Guid ProductId, int Quantity)[] lines) => new(
        lines.Select(l => new OrderLineInput(l.ProductId, l.Quantity)).ToList(),
        new AddressInput("Nguyễn Văn A", "0901234567", "1 Lê Lợi", "Bến Nghé", "Quận 1", "TP HCM", null),
        PaymentMethodType.CreditCard);

    /// <summary>Đặt một đơn đủ hàng bằng người dùng hiện tại; đơn ra ở trạng thái chờ thanh toán.</summary>
    public static async Task<OrderDto> PlaceOrderAsync(this ServiceTestHost<OrderDbContext> host,
        int quantity = 2, decimal unitPrice = 150_000m)
    {
        var productId = host.Catalog().AddProduct(unitPrice);
        host.Inventory().SetStock(productId, quantity);

        var result = await host.SendAsync(PlaceOrderCommand((productId, quantity)));
        DomainAssert.Succeeded(result);
        return result.Value;
    }

    public static Task<OrderAggregate?> OrderAsync(this ServiceTestHost<OrderDbContext> host, Guid orderId) =>
        host.WithDbAsync(db => db.Orders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == orderId));
}

/// <summary>Một host và một database riêng cho mỗi lớp test.</summary>
public sealed class OrderFixture : IAsyncLifetime
{
    public ServiceTestHost<OrderDbContext> Host { get; private set; } = null!;

    public async Task InitializeAsync() => Host = await OrderTestHost.StartAsync();

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();   // null khi InitializeAsync đã lỗi
    }
}
