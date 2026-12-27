using BuildingBlocks.Testing;
using Inventory.Domain.Entities;
using Inventory.Domain.Events;

namespace Inventory.Tests;

/// <summary>Luật cộng trừ tồn của StockItem. Không cần database.</summary>
public sealed class StockItemTests
{
    private static StockItem Stock(int onHand, int reorderLevel = 0)
    {
        var item = StockItem.Create(Guid.NewGuid(), "sku-1", onHand, reorderLevel);
        item.ClearDomainEvents();
        return item;
    }

    [Fact]
    public void Tao_moi_viet_hoa_sku_va_phat_su_kien_muc_ton()
    {
        var productId = Guid.NewGuid();

        var item = StockItem.Create(productId, "abc-1", 7, reorderLevel: 2, warehouseCode: "HN");

        Assert.Equal(productId, item.ProductId);
        Assert.Equal("ABC-1", item.Sku);
        Assert.Equal("HN", item.WarehouseCode);
        Assert.Equal(7, item.QuantityOnHand);
        Assert.Equal(0, item.QuantityReserved);
        Assert.Equal(7, item.QuantityAvailable);

        var raised = Assert.IsType<StockLevelChangedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.Equal((productId, "ABC-1", 7, 7),
            (raised.ProductId, raised.Sku, raised.QuantityOnHand, raised.QuantityAvailable));
    }

    [Fact]
    public void Tao_moi_voi_so_luong_am_bi_tu_choi()
    {
        DomainAssert.Throws("stock.negative_quantity", () => StockItem.Create(Guid.NewGuid(), "A", -1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    public void Nhap_kho_so_luong_khong_duong_bi_tu_choi(int quantity)
    {
        var item = Stock(5);

        DomainAssert.Throws("stock.invalid_quantity", () => item.Receive(quantity));

        Assert.Equal(5, item.QuantityOnHand);
        Assert.Empty(item.DomainEvents);
    }

    [Fact]
    public void Nhap_kho_cong_vao_ton_thuc_va_phat_su_kien()
    {
        var item = Stock(5);

        item.Receive(3);

        Assert.Equal(8, item.QuantityOnHand);
        Assert.Equal(8, item.QuantityAvailable);
        var raised = Assert.IsType<StockLevelChangedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.Equal(8, raised.QuantityOnHand);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void Giu_cho_so_luong_khong_duong_bi_tu_choi(int quantity)
    {
        var item = Stock(5);

        DomainAssert.Throws("stock.invalid_quantity", () => item.TryReserve(quantity));

        Assert.Equal(0, item.QuantityReserved);
    }

    [Fact]
    public void Giu_cho_tang_so_dang_giu_giam_so_ban_duoc_ton_thuc_khong_doi()
    {
        var item = Stock(10);

        Assert.True(item.TryReserve(4));

        Assert.Equal(10, item.QuantityOnHand);
        Assert.Equal(4, item.QuantityReserved);
        Assert.Equal(6, item.QuantityAvailable);
        var raised = Assert.IsType<StockLevelChangedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.Equal((10, 6), (raised.QuantityOnHand, raised.QuantityAvailable));
    }

    [Fact]
    public void Giu_cho_dung_bang_so_ban_duoc_thi_duoc()
    {
        var item = Stock(5);

        Assert.True(item.TryReserve(5));

        Assert.Equal(0, item.QuantityAvailable);
    }

    [Fact]
    public void Giu_cho_vuot_so_ban_duoc_tra_false_va_khong_doi_gi()
    {
        var item = Stock(5);
        Assert.True(item.TryReserve(3));
        item.ClearDomainEvents();

        // Tồn thực còn 5 nhưng chỉ 2 bán được: hàng đã giữ không bán cho đơn khác
        Assert.False(item.TryReserve(3));

        Assert.Equal(3, item.QuantityReserved);
        Assert.Equal(2, item.QuantityAvailable);
        Assert.Empty(item.DomainEvents);
    }

    [Fact]
    public void Cham_nguong_canh_bao_thi_phat_them_su_kien_sap_het_hang()
    {
        var item = Stock(10, reorderLevel: 5);

        item.TryReserve(4);   // còn 6, chưa chạm ngưỡng
        Assert.IsType<StockLevelChangedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.False(item.IsLowStock);
        item.ClearDomainEvents();

        item.TryReserve(1);   // còn 5, bằng ngưỡng

        Assert.True(item.IsLowStock);
        Assert.Equal(2, item.DomainEvents.Count);
        var low = Assert.Single(item.DomainEvents.OfType<LowStockDetectedDomainEvent>());
        Assert.Equal((5, 5), (low.QuantityAvailable, low.ReorderLevel));
    }

    [Fact]
    public void Nha_giu_cho_tra_hang_ve_ban_duoc()
    {
        var item = Stock(10);
        item.TryReserve(6);

        item.ReleaseReservation(4);

        Assert.Equal(2, item.QuantityReserved);
        Assert.Equal(8, item.QuantityAvailable);
        Assert.Equal(10, item.QuantityOnHand);
    }

    [Fact]
    public void Nha_nhieu_hon_dang_giu_thi_ve_0_khong_am()
    {
        var item = Stock(10);
        item.TryReserve(2);

        item.ReleaseReservation(5);

        Assert.Equal(0, item.QuantityReserved);
        Assert.Equal(10, item.QuantityAvailable);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Nha_so_luong_khong_duong_khong_lam_gi(int quantity)
    {
        var item = Stock(10);
        item.TryReserve(2);
        item.ClearDomainEvents();

        item.ReleaseReservation(quantity);

        Assert.Equal(2, item.QuantityReserved);
        Assert.Empty(item.DomainEvents);
    }

    [Fact]
    public void Chot_giu_cho_tru_ca_ton_thuc_lan_so_dang_giu()
    {
        var item = Stock(10);
        item.TryReserve(4);

        item.CommitReservation(4);

        Assert.Equal(6, item.QuantityOnHand);
        Assert.Equal(0, item.QuantityReserved);
        Assert.Equal(6, item.QuantityAvailable);
    }

    [Fact]
    public void Chot_nhieu_hon_dang_giu_bi_tu_choi_va_khong_doi_gi()
    {
        var item = Stock(10);
        item.TryReserve(2);

        DomainAssert.Throws("stock.commit_exceeds_reserved", () => item.CommitReservation(3));

        Assert.Equal(10, item.QuantityOnHand);
        Assert.Equal(2, item.QuantityReserved);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Chot_so_luong_khong_duong_khong_lam_gi(int quantity)
    {
        var item = Stock(10);
        item.TryReserve(2);

        item.CommitReservation(quantity);

        Assert.Equal(10, item.QuantityOnHand);
        Assert.Equal(2, item.QuantityReserved);
    }

    [Fact]
    public void Kiem_ke_khong_duoc_dua_ton_thuc_xuong_duoi_so_dang_giu()
    {
        var item = Stock(10);
        item.TryReserve(4);

        DomainAssert.Throws("stock.adjust_below_reserved", () => item.Adjust(3, "Kiểm kê"));
        Assert.Equal(10, item.QuantityOnHand);

        item.Adjust(4, "Kiểm kê");   // bằng số đang giữ thì được
        Assert.Equal(4, item.QuantityOnHand);
        Assert.Equal(0, item.QuantityAvailable);
    }

    [Fact]
    public void Nguong_canh_bao_khong_duoc_am()
    {
        var item = Stock(10);

        DomainAssert.Throws("stock.invalid_reorder", () => item.SetReorderLevel(-1));

        item.SetReorderLevel(0);
        Assert.Equal(0, item.ReorderLevel);
    }

    [Fact]
    public void Doi_sku_theo_catalog_thi_viet_hoa()
    {
        var item = Stock(1);

        item.SyncSku("moi-9");

        Assert.Equal("MOI-9", item.Sku);
    }
}
