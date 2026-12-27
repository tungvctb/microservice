using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Infrastructure.Outbox;
using BuildingBlocks.Testing;
using Inventory.Application.Common;
using Inventory.Application.Reservations.Commands;
using Inventory.Domain.Enums;
using Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Inventory.Tests;

/// <summary>
/// ReserveStock trên PostgreSQL thật: giữ chỗ tất cả hoặc không gì cả, gọi lại không giữ hai lần,
/// nhiều đơn tranh nhau không bán quá số tồn.
/// </summary>
public sealed class ReserveStockTests : IClassFixture<InventoryFixture>
{
    private readonly ServiceTestHost<InventoryDbContext> _host;

    public ReserveStockTests(InventoryFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
    }

    private Task<Result<ReserveStockResult>> ReserveAsync(Guid orderId, params (Guid ProductId, int Quantity)[] lines) =>
        _host.SendAsync(new ReserveStockCommand(orderId,
            lines.Select(l => new ReserveLineInput(l.ProductId, l.Quantity)).ToList()));

    private Task<int> ReservedMovementsAsync(Guid productId) =>
        _host.WithDbAsync(db => db.StockMovements.CountAsync(m =>
            m.ProductId == productId && m.Type == StockMovementType.Reserved));

    [Fact]
    public async Task Du_hang_thi_giu_cho_ghi_bien_dong_va_outbox_trong_cung_lan_luu()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = Guid.NewGuid();

        var result = await ReserveAsync(orderId, (productId, 4));

        DomainAssert.Succeeded(result);
        Assert.True(result.Value.Success);
        Assert.Empty(result.Value.Insufficient);

        var reservation = await _host.ReservationAsync(orderId);
        Assert.NotNull(reservation);
        Assert.Equal(result.Value.ReservationId, reservation.Id);
        Assert.Equal(ReservationStatus.Pending, reservation.Status);
        Assert.Equal((productId, 4), Assert.Single(reservation.Lines.Select(l => (l.ProductId, l.Quantity))));

        var stock = await _host.StockAsync(productId);
        Assert.Equal((10, 4, 6), (stock.QuantityOnHand, stock.QuantityReserved, stock.QuantityAvailable));

        var movement = await _host.WithDbAsync(db => db.StockMovements.AsNoTracking()
            .SingleAsync(m => m.ProductId == productId && m.Type == StockMovementType.Reserved));
        Assert.Equal((4, 6, orderId.ToString()), (movement.Quantity, movement.QuantityAfter, movement.Reference));

        // Event của giữ chỗ nằm trong outbox, khóa theo đơn hàng
        var reservedRow = Assert.Single(await _host.OutboxForAsync(orderId));
        Assert.Equal(KafkaTopics.InventoryEvents, reservedRow.Topic);
        Assert.Null(reservedRow.ProcessedOnUtc);
        var reserved = reservedRow.ReadAs<StockReservedIntegrationEvent>();
        Assert.Equal((orderId, reservation.Id), (reserved.OrderId, reserved.ReservationId));
        Assert.Equal(new ReservedLine(productId, 4), Assert.Single(reserved.Lines));

        // Event mức tồn khóa theo sản phẩm: một dòng lúc tạo tồn, một dòng sau khi giữ
        var levels = (await _host.OutboxForAsync(productId))
            .Where(m => m.EventType == "inventory.level_changed")
            .Select(m => m.ReadAs<StockLevelChangedIntegrationEvent>().QuantityAvailable)
            .ToList();
        Assert.Equal(new[] { 10, 6 }, levels);
    }

    [Fact]
    public async Task Giu_cho_lam_ton_cham_nguong_thi_ghi_outbox_canh_bao_sap_het()
    {
        var productId = await _host.SeedStockAsync(10, reorderLevel: 7);
        async Task<List<OutboxMessage>> WarningsAsync() =>
            (await _host.OutboxForAsync(productId)).Where(m => m.EventType == "inventory.low_stock").ToList();

        await ReserveAsync(Guid.NewGuid(), (productId, 2));
        Assert.Empty(await WarningsAsync());   // còn 8, trên ngưỡng

        await ReserveAsync(Guid.NewGuid(), (productId, 1));

        var row = Assert.Single(await WarningsAsync());
        Assert.Equal(KafkaTopics.InventoryEvents, row.Topic);
        var low = row.ReadAs<LowStockDetectedIntegrationEvent>();
        var sku = (await _host.StockAsync(productId)).Sku;
        Assert.Equal((productId, sku, 7, 7), (low.ProductId, low.Sku, low.QuantityAvailable, low.ReorderLevel));
    }

    [Fact]
    public async Task Thieu_mot_dong_thi_khong_giu_dong_nao()
    {
        var enough = await _host.SeedStockAsync(10);
        var scarce = await _host.SeedStockAsync(1);
        var unknown = Guid.NewGuid();   // chưa có bản ghi tồn kho
        var orderId = Guid.NewGuid();

        var result = await ReserveAsync(orderId, (enough, 2), (scarce, 3), (unknown, 1));

        // Thiếu hàng là kết quả nghiệp vụ bình thường, không phải lỗi
        DomainAssert.Succeeded(result);
        Assert.False(result.Value.Success);
        Assert.Null(result.Value.ReservationId);
        Assert.Equal(
            new[] { new InsufficientStockDto(scarce, 3, 1), new InsufficientStockDto(unknown, 1, 0) },
            result.Value.Insufficient);

        Assert.Null(await _host.ReservationAsync(orderId));
        Assert.Equal(0, (await _host.StockAsync(enough)).QuantityReserved);
        Assert.Equal(0, (await _host.StockAsync(scarce)).QuantityReserved);
        Assert.Equal(0, await ReservedMovementsAsync(enough));
        Assert.Empty(await _host.OutboxForAsync(orderId));
    }

    [Fact]
    public async Task Goi_lai_cung_don_tra_giu_cho_cu_khong_giu_hai_lan()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = Guid.NewGuid();

        var first = await ReserveAsync(orderId, (productId, 3));
        var second = await ReserveAsync(orderId, (productId, 3));

        Assert.True(first.Value.Success);
        Assert.True(second.Value.Success);
        Assert.Equal(first.Value.ReservationId, second.Value.ReservationId);

        Assert.Equal(3, (await _host.StockAsync(productId)).QuantityReserved);
        Assert.Equal(1, await ReservedMovementsAsync(productId));
        Assert.Single(await _host.OutboxForAsync(orderId));
    }

    [Fact]
    public async Task Goi_lai_sau_khi_da_chot_van_tra_giu_cho_cu()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = Guid.NewGuid();
        var first = await ReserveAsync(orderId, (productId, 3));
        DomainAssert.Succeeded(await _host.SendAsync(new CommitReservationCommand(orderId)));

        var again = await ReserveAsync(orderId, (productId, 3));

        Assert.True(again.Value.Success);
        Assert.Equal(first.Value.ReservationId, again.Value.ReservationId);
        var stock = await _host.StockAsync(productId);
        Assert.Equal((7, 0), (stock.QuantityOnHand, stock.QuantityReserved));
    }

    [Fact]
    public async Task Cung_mot_don_goi_dong_thoi_cung_chi_giu_mot_lan()
    {
        var productId = await _host.SeedStockAsync(10);
        var orderId = Guid.NewGuid();

        // Lượt chậm chân hoặc thấy giữ chỗ cũ, hoặc bị chỉ mục duy nhất theo đơn hàng chặn
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try { return (await ReserveAsync(orderId, (productId, 3))).Value.Success; }
            catch (DbUpdateException) { return false; }
        })));

        Assert.Contains(true, outcomes);
        Assert.Equal(3, (await _host.StockAsync(productId)).QuantityReserved);
        Assert.Equal(1, await _host.WithDbAsync(db => db.Reservations.CountAsync(r => r.OrderId == orderId)));
        Assert.Equal(1, await ReservedMovementsAsync(productId));
    }

    [Fact]
    public async Task Nhieu_don_tranh_nhau_thi_tong_giu_khong_vuot_so_ton()
    {
        const int stock = 5, contenders = 12;
        var productId = await _host.SeedStockAsync(stock);
        var orders = Enumerable.Range(0, contenders).Select(_ => Guid.NewGuid()).ToList();

        var results = await Task.WhenAll(orders.Select(o => Task.Run(() => ReserveAsync(o, (productId, 1)))));

        Assert.All(results, DomainAssert.Succeeded);
        Assert.Equal(stock, results.Count(r => r.Value.Success));
        Assert.All(results.Where(r => !r.Value.Success), r =>
            Assert.Equal(new InsufficientStockDto(productId, 1, 0), Assert.Single(r.Value.Insufficient)));

        var item = await _host.StockAsync(productId);
        Assert.Equal((stock, stock, 0), (item.QuantityOnHand, item.QuantityReserved, item.QuantityAvailable));
        Assert.Equal(stock, await _host.WithDbAsync(db => db.Reservations.CountAsync(r => orders.Contains(r.OrderId))));
        Assert.Equal(stock, await ReservedMovementsAsync(productId));
    }

    [Fact]
    public async Task Hai_don_cung_luc_tranh_mon_hang_cuoi_chi_mot_don_giu_duoc()
    {
        var productId = await _host.SeedStockAsync(5);
        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();

        var results = await Task.WhenAll(
            Task.Run(() => ReserveAsync(orderA, (productId, 5))),
            Task.Run(() => ReserveAsync(orderB, (productId, 5))));

        var winner = Assert.Single(results, r => r.Value.Success);
        var loser = Assert.Single(results, r => !r.Value.Success);
        Assert.NotNull(winner.Value.ReservationId);
        Assert.Equal(new InsufficientStockDto(productId, 5, 0), Assert.Single(loser.Value.Insufficient));
        Assert.Equal(5, (await _host.StockAsync(productId)).QuantityReserved);
    }

    [Fact]
    public async Task Khoa_phan_tan_mat_tac_dung_thi_version_cua_dong_ton_van_chan_ban_qua()
    {
        // Như khi khóa Redis hết hạn giữa chừng: ai cũng "giữ được khóa" và cùng đọc thấy còn hàng.
        _host.Locks.Behavior = LockBehavior.AlwaysGranted;
        const int contenders = 4;
        var productId = await _host.SeedStockAsync(5);
        var orders = Enumerable.Range(0, contenders).Select(_ => Guid.NewGuid()).ToList();

        // Giữ khóa dòng tồn kho để cả bốn đơn đều đã đọc "còn 5" rồi mới tới lượt ghi
        await using var holder = new NpgsqlConnection(_host.Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
                         "SELECT 1 FROM inventory.stock_items WHERE product_id = @id FOR UPDATE", holder, transaction))
        {
            hold.Parameters.AddWithValue("id", productId);
            await hold.ExecuteScalarAsync();
        }

        var attempts = orders.Select(o => Task.Run(async () =>
        {
            try { return (await ReserveAsync(o, (productId, 5))).Value.Success ? "giữ được" : "thiếu hàng"; }
            catch (DbUpdateConcurrencyException) { return "xung đột version"; }
        })).ToList();

        await Eventually.TrueAsync(async () => await _host.Database.WaitingOnLockAsync() == contenders,
            "cả bốn đơn cùng chờ ghi dòng tồn kho", diagnostics: _host.Problems);
        await transaction.CommitAsync();

        var outcomes = await Task.WhenAll(attempts);

        Assert.Equal(1, outcomes.Count(o => o == "giữ được"));
        Assert.Equal(contenders - 1, outcomes.Count(o => o == "xung đột version"));

        var item = await _host.StockAsync(productId);
        Assert.Equal((5, 5), (item.QuantityOnHand, item.QuantityReserved));
        Assert.Equal(1, await _host.WithDbAsync(db => db.Reservations.CountAsync(r => orders.Contains(r.OrderId))));
        Assert.Equal(1, await ReservedMovementsAsync(productId));
    }

    [Fact]
    public async Task Khong_lay_duoc_khoa_thi_bao_ban_va_khong_dung_vao_ton()
    {
        _host.Locks.Behavior = LockBehavior.NeverGranted;
        var productId = await _host.SeedStockAsync(5);
        var orderId = Guid.NewGuid();

        var result = await ReserveAsync(orderId, (productId, 1));

        DomainAssert.Failed(result, "stock.lock_timeout", ErrorType.Conflict);
        Assert.Equal(0, (await _host.StockAsync(productId)).QuantityReserved);
        Assert.Null(await _host.ReservationAsync(orderId));
    }

    [Fact]
    public async Task Giu_cho_co_xin_khoa_theo_tung_san_pham()
    {
        var first = await _host.SeedStockAsync(5);
        var second = await _host.SeedStockAsync(5);
        var before = _host.Locks.GrantedCount;

        await ReserveAsync(Guid.NewGuid(), (first, 1), (second, 1));

        Assert.Equal(before + 2, _host.Locks.GrantedCount);
    }

    [Fact]
    public async Task Lenh_khong_hop_le_bi_validator_chan_truoc_khi_vao_handler()
    {
        var productId = await _host.SeedStockAsync(5);

        var noLines = await ReserveAsync(Guid.NewGuid());
        var zeroQuantity = await ReserveAsync(Guid.NewGuid(), (productId, 0));
        var noOrder = await ReserveAsync(Guid.Empty, (productId, 1));

        DomainAssert.Failed(noLines, "validation.failed", ErrorType.Validation);
        DomainAssert.Failed(zeroQuantity, "validation.failed", ErrorType.Validation);
        DomainAssert.Failed(noOrder, "validation.failed", ErrorType.Validation);
        Assert.Equal(0, (await _host.StockAsync(productId)).QuantityReserved);
    }
}
