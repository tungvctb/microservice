using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Order.Application.Orders.Commands;
using Order.Domain.Enums;
using Order.Infrastructure.Persistence;

namespace Order.Tests;

/// <summary>
/// Đặt hàng qua dispatcher thật, PostgreSQL thật. Catalog và Inventory là cổng gRPC nên dùng bản trong bộ nhớ.
/// </summary>
public sealed class PlaceOrderTests : IClassFixture<OrderFixture>
{
    private readonly ServiceTestHost<OrderDbContext> _host;

    public PlaceOrderTests(OrderFixture fixture)
    {
        _host = fixture.Host;
        _host.ResetDoubles();
        _host.Catalog().Failure = null;
        _host.Inventory().Failure = null;
    }

    /// <summary>Mỗi test dùng một khách riêng (ResetDoubles), nên đếm theo khách là đếm đúng đơn của test đó.</summary>
    private Task<int> MyOrdersAsync()
    {
        var customer = _host.CurrentUser.UserId!.Value;
        return _host.WithDbAsync(db => db.Orders.CountAsync(o => o.CustomerId == customer));
    }

    private Task<int> OutboxCountAsync() => _host.WithDbAsync(db => db.OutboxMessages.CountAsync());

    [Fact]
    public async Task Du_hang_thi_luu_don_cho_thanh_toan_va_ghi_outbox_order_placed()
    {
        var productId = _host.Catalog().AddProduct(150_000m, "AO-1", "Áo");
        _host.Inventory().SetStock(productId, 10);

        var result = await _host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 2)));

        DomainAssert.Succeeded(result);
        var order = await _host.OrderAsync(result.Value.Id);
        Assert.NotNull(order);
        Assert.Equal((OrderStatus.AwaitingPayment, 300_000m, "VND"),
            (order.Status, order.TotalAmount.Amount, order.TotalAmount.Currency));
        Assert.Equal((_host.CurrentUser.UserId!.Value, "khach@test.local"), (order.CustomerId, order.CustomerEmail));
        Assert.Equal(_host.Inventory().ReservationOf(order.Id), order.ReservationId);
        Assert.Equal(("AO-1", "Áo", 2, 150_000m),
            Assert.Single(order.Lines.Select(l => (l.Sku, l.ProductName, l.Quantity, l.UnitPrice.Amount))));

        // Giữ chỗ 15 phút, đúng một lần
        Assert.Equal(900, Assert.Single(_host.Inventory().ReserveCalls, c => c.OrderId == order.Id).TtlSeconds);
        Assert.Equal(8, _host.Inventory().Available(productId));

        var row = Assert.Single(await _host.OutboxForAsync(order.Id));
        Assert.Equal(("order.placed", KafkaTopics.OrderEvents), (row.EventType, row.Topic));
        var placed = row.ReadAs<OrderPlacedIntegrationEvent>();
        Assert.Equal((order.Id, order.OrderNumber, 300_000m, "CreditCard"),
            (placed.OrderId, placed.OrderNumber, placed.TotalAmount, placed.PaymentMethod));
        Assert.Equal((productId, 2), Assert.Single(placed.Lines.Select(l => (l.ProductId, l.Quantity))));
    }

    [Fact]
    public async Task Hai_dong_cung_san_pham_duoc_gop_lam_mot()
    {
        var productId = _host.Catalog().AddProduct(100_000m);
        _host.Inventory().SetStock(productId, 5);

        var result = await _host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 2), (productId, 3)));

        DomainAssert.Succeeded(result);
        Assert.Equal(5, Assert.Single(result.Value.Lines).Quantity);
        Assert.Equal(500_000m, result.Value.TotalAmount);
        Assert.Equal(0, _host.Inventory().Available(productId));
    }

    [Fact]
    public async Task Thieu_hang_thi_bao_het_hang_khong_luu_don_khong_ghi_outbox()
    {
        var productId = _host.Catalog().AddProduct(150_000m);
        _host.Inventory().SetStock(productId, 1);
        var outboxBefore = await OutboxCountAsync();

        var result = await _host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 2)));

        DomainAssert.Failed(result, "order.out_of_stock", ErrorType.Conflict);
        Assert.Equal(0, await MyOrdersAsync());
        Assert.Equal(outboxBefore, await OutboxCountAsync());
        Assert.Equal(1, _host.Inventory().Available(productId));
    }

    [Fact]
    public async Task San_pham_khong_hop_le_thi_dung_truoc_khi_goi_kho()
    {
        var callsBefore = _host.Inventory().ReserveCalls.Count;

        var result = await _host.SendAsync(OrderTestHost.PlaceOrderCommand((Guid.NewGuid(), 1)));

        DomainAssert.Failed(result, "order.product_invalid", ErrorType.Validation);
        Assert.Equal(callsBefore, _host.Inventory().ReserveCalls.Count);
        Assert.Equal(0, await MyOrdersAsync());
    }

    [Fact]
    public async Task Dich_vu_san_pham_loi_thi_bao_loi_va_khong_giu_cho()
    {
        var productId = _host.Catalog().AddProduct(150_000m);
        _host.Inventory().SetStock(productId, 10);
        _host.Catalog().Failure = new InvalidOperationException("Catalog không phản hồi (Unavailable).");

        var result = await _host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 1)));

        DomainAssert.Failed(result, "order.catalog_unavailable", ErrorType.Failure);
        Assert.Equal(10, _host.Inventory().Available(productId));
        Assert.Equal(0, await MyOrdersAsync());
    }

    [Fact]
    public async Task Dich_vu_kho_loi_thi_bao_loi_khong_luu_don_khong_ghi_outbox()
    {
        var productId = _host.Catalog().AddProduct(150_000m);
        _host.Inventory().Failure = new InvalidOperationException("Inventory không phản hồi (DeadlineExceeded).");
        var outboxBefore = await OutboxCountAsync();

        var result = await _host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 1)));

        DomainAssert.Failed(result, "order.inventory_unavailable", ErrorType.Failure);
        Assert.Equal(0, await MyOrdersAsync());
        Assert.Equal(outboxBefore, await OutboxCountAsync());
    }

    [Fact]
    public async Task Giu_cho_xong_ma_luu_don_hong_thi_nha_hang_ngay()
    {
        // DB riêng vì trigger làm mọi lần ghi đơn đều hỏng, xảy ra sau khi đã giữ chỗ
        await using var host = await OrderTestHost.StartAsync();
        await using (var connection = new NpgsqlConnection(host.Database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var trigger = new NpgsqlCommand("""
                CREATE FUNCTION ordering.tu_choi_don() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION 'bảng đơn đang hỏng'; END $$;
                CREATE TRIGGER tu_choi_don BEFORE INSERT ON ordering.orders
                FOR EACH ROW EXECUTE FUNCTION ordering.tu_choi_don();
                """, connection);
            await trigger.ExecuteNonQueryAsync();
        }

        var productId = host.Catalog().AddProduct(150_000m);
        host.Inventory().SetStock(productId, 10);

        await Assert.ThrowsAsync<DbUpdateException>(
            () => host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 4))));

        var reserved = Assert.Single(host.Inventory().ReserveCalls).OrderId;
        Assert.Contains(reserved, host.Inventory().Released);
        Assert.Equal(10, host.Inventory().Available(productId));
        Assert.Equal(0, await host.WithDbAsync(db => db.Orders.CountAsync()));
        Assert.Empty(await host.OutboxForAsync(reserved));
    }

    private static PlaceOrderCommand WithText(PlaceOrderCommand command, string field, string value) => field switch
    {
        "Ward" => command with { ShippingAddress = command.ShippingAddress with { Ward = value } },
        "District" => command with { ShippingAddress = command.ShippingAddress with { District = value } },
        "Note" => command with { ShippingAddress = command.ShippingAddress with { Note = value } },
        "CustomerEmail" => command with { CustomerEmail = value },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null)
    };

    [Theory]
    [InlineData("Ward", 100)]
    [InlineData("District", 100)]
    [InlineData("Note", 300)]
    [InlineData("CustomerEmail", 200)]
    public async Task Dai_dung_muc_toi_da_thi_dat_duoc(string field, int max)
    {
        var productId = _host.Catalog().AddProduct(150_000m);
        _host.Inventory().SetStock(productId, 10);
        var command = WithText(OrderTestHost.PlaceOrderCommand((productId, 1)), field, new string('x', max));

        var result = await _host.SendAsync(command);

        DomainAssert.Succeeded(result);
        Assert.Equal(1, await MyOrdersAsync());
    }

    [Theory]
    [InlineData("Ward", 100, "Phường, xã tối đa 100 ký tự.")]
    [InlineData("District", 100, "Quận, huyện tối đa 100 ký tự.")]
    [InlineData("Note", 300, "Ghi chú tối đa 300 ký tự.")]
    [InlineData("CustomerEmail", 200, "Email tối đa 200 ký tự.")]
    public async Task Dai_qua_muc_toi_da_thi_bi_chan_truoc_khi_goi_dich_vu(string field, int max, string message)
    {
        var productId = _host.Catalog().AddProduct(150_000m);
        _host.Inventory().SetStock(productId, 10);
        var command = WithText(OrderTestHost.PlaceOrderCommand((productId, 1)), field, new string('x', max + 1));
        var catalogCalls = _host.Catalog().Calls.Count;
        var reserveCalls = _host.Inventory().ReserveCalls.Count;

        var result = await _host.SendAsync(command);

        DomainAssert.Failed(result, "validation.failed", ErrorType.Validation);
        Assert.Contains(message, result.Error.Message);
        Assert.Equal(catalogCalls, _host.Catalog().Calls.Count);
        Assert.Equal(reserveCalls, _host.Inventory().ReserveCalls.Count);
        Assert.Equal(0, await MyOrdersAsync());
    }

    [Fact]
    public async Task Chua_dang_nhap_thi_khong_dat_duoc_va_khong_goi_dich_vu_nao()
    {
        var productId = _host.Catalog().AddProduct(150_000m);
        var callsBefore = _host.Catalog().Calls.Count;
        _host.CurrentUser.SignOut();

        var result = await _host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 1)));

        DomainAssert.Failed(result, "order.forbidden", ErrorType.Forbidden);
        Assert.Equal(callsBefore, _host.Catalog().Calls.Count);
    }

    [Fact]
    public async Task Lenh_khong_hop_le_bi_validator_chan()
    {
        var productId = _host.Catalog().AddProduct(150_000m);
        var valid = OrderTestHost.PlaceOrderCommand((productId, 1));

        DomainAssert.Failed(await _host.SendAsync(OrderTestHost.PlaceOrderCommand()),
            "validation.failed", ErrorType.Validation);
        DomainAssert.Failed(await _host.SendAsync(OrderTestHost.PlaceOrderCommand((productId, 1001))),
            "validation.failed", ErrorType.Validation);
        DomainAssert.Failed(
            await _host.SendAsync(valid with { ShippingAddress = valid.ShippingAddress with { Phone = "abc" } }),
            "validation.failed", ErrorType.Validation);
    }
}
