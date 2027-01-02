using BuildingBlocks.Core.Domain;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Product.Domain.Entities;
using Product.Domain.Errors;
using Product.Domain.Events;

namespace Product.Tests;

/// <summary>Luật của sản phẩm, danh mục và Money. Không cần database.</summary>
public sealed class ProductDomainTests
{
    private static readonly Guid CategoryId = Guid.NewGuid();

    private static ProductItem Item(decimal price = 100_000m)
    {
        var item = ProductItem.Create("sku-1", "Bàn phím", "Mô tả", price, "VND", CategoryId, null, 5);
        item.ClearDomainEvents();
        return item;
    }

    // ---------- Sản phẩm ----------

    [Fact]
    public void Tao_san_pham_chuan_hoa_du_lieu_va_phat_ProductCreated_kem_ton_dau()
    {
        var item = ProductItem.Create(" ban-phim_1 ", "  Bàn phím ", " Cơ ", 1_250_000m, "vnd", CategoryId, "http://anh", 12);

        Assert.Equal(("BAN-PHIM_1", "Bàn phím", "Cơ", true), (item.Sku, item.Name, item.Description, item.IsActive));
        Assert.Equal((1_250_000m, "VND"), (item.Price.Amount, item.Price.Currency));
        var created = Assert.IsType<ProductCreatedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.Equal((item.Id, "BAN-PHIM_1", 1_250_000m, "VND", CategoryId, 12),
            (created.ProductId, created.Sku, created.Price, created.Currency, created.CategoryId, created.InitialStock));
    }

    [Theory]
    [InlineData(" ", "Tên", "product.sku_required")]
    [InlineData("SKU", "", "product.name_required")]
    public void Thieu_sku_hoac_ten_bi_tu_choi(string sku, string name, string code)
    {
        DomainAssert.Throws(code, () => ProductItem.Create(sku, name, null, 1m, "VND", CategoryId, null));
    }

    [Fact]
    public void Sua_thong_tin_phat_ProductUpdated_va_khong_nhan_ten_rong()
    {
        var item = Item();
        var otherCategory = Guid.NewGuid();

        DomainAssert.Throws("product.name_required", () => item.UpdateDetails(" ", null, otherCategory, null));
        Assert.Equal(("Bàn phím", CategoryId), (item.Name, item.CategoryId));
        Assert.Empty(item.DomainEvents);

        item.UpdateDetails(" Bàn phím mới ", null, otherCategory, "http://anh");

        Assert.Equal(("Bàn phím mới", otherCategory, "http://anh"), (item.Name, item.CategoryId, item.ImageUrl));
        var updated = Assert.IsType<ProductUpdatedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.Equal((item.Id, "Bàn phím mới", true), (updated.ProductId, updated.Name, updated.IsActive));
    }

    [Fact]
    public void Doi_gia_phat_gia_cu_va_gia_moi()
    {
        var item = Item(100_000m);

        item.ChangePrice(120_000m, "VND");

        Assert.Equal(120_000m, item.Price.Amount);
        var changed = Assert.IsType<ProductPriceChangedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.Equal((100_000m, 120_000m, "VND"), (changed.OldPrice, changed.NewPrice, changed.Currency));
    }

    [Fact]
    public void Dat_lai_dung_gia_cu_thi_khong_phat_su_kien()
    {
        var item = Item(100_000m);

        item.ChangePrice(100_000.001m, "vnd");   // làm tròn 2 số lẻ nên vẫn là giá cũ

        Assert.Empty(item.DomainEvents);
    }

    [Fact]
    public void Gia_am_bi_tu_choi_va_giu_gia_cu()
    {
        var item = Item(100_000m);

        Assert.Throws<ArgumentOutOfRangeException>(() => item.ChangePrice(-1m, "VND"));

        Assert.Equal(100_000m, item.Price.Amount);
        Assert.Empty(item.DomainEvents);
    }

    [Fact]
    public void Ngung_ban_phat_su_kien_mot_lan()
    {
        var item = Item();

        item.SetActive(true);   // đang bán sẵn, không đổi gì
        Assert.Empty(item.DomainEvents);

        item.SetActive(false);
        item.SetActive(false);

        Assert.False(item.IsActive);
        Assert.False(Assert.IsType<ProductUpdatedDomainEvent>(Assert.Single(item.DomainEvents)).IsActive);
    }

    [Fact]
    public void Xoa_phat_ProductDeleted()
    {
        var item = Item();

        item.MarkDeleted();

        var deleted = Assert.IsType<ProductDeletedDomainEvent>(Assert.Single(item.DomainEvents));
        Assert.Equal((item.Id, "SKU-1"), (deleted.ProductId, deleted.Sku));
    }

    // ---------- Danh mục ----------

    [Fact]
    public void Danh_muc_moi_dang_hoat_dong_ten_cat_khoang_trang_slug_khong_co_gach_thua()
    {
        var category = Category.Create("  Do choi -- & Qua  ", " Mô tả ");

        Assert.Equal(("Do choi -- & Qua", "do-choi-qua", "Mô tả", true),
            (category.Name, category.Slug, category.Description, category.IsActive));

        category.Update("Sach 2026", null, isActive: false);
        Assert.Equal(("Sach 2026", "sach-2026", null, false),
            (category.Name, category.Slug, category.Description, category.IsActive));
    }

    [Fact]
    public void Slug_bo_dau_tieng_Viet()
    {
        Assert.Equal("dien-tu", Category.Create("Điện tử").Slug);
    }

    [Theory]
    [InlineData("aáàảãạ", 'a')]
    [InlineData("ăắằẳẵặ", 'a')]
    [InlineData("âấầẩẫậ", 'a')]
    [InlineData("eéèẻẽẹ", 'e')]
    [InlineData("êếềểễệ", 'e')]
    [InlineData("iíìỉĩị", 'i')]
    [InlineData("oóòỏõọ", 'o')]
    [InlineData("ôốồổỗộ", 'o')]
    [InlineData("ơớờởỡợ", 'o')]
    [InlineData("uúùủũụ", 'u')]
    [InlineData("ưứừửữự", 'u')]
    [InlineData("yýỳỷỹỵ", 'y')]
    [InlineData("đ", 'd')]
    public void Slug_doi_moi_chu_co_dau_ca_hoa_va_thuong(string letters, char plain)
    {
        var expected = new string(plain, letters.Length);

        Assert.Equal(expected, Category.Create(letters).Slug);
        Assert.Equal(expected, Category.Create(letters.ToUpperInvariant()).Slug);
        Assert.All(letters, c => Assert.NotEqual(c, char.ToUpperInvariant(c)));
    }

    [Fact]
    public void Slug_bo_dau_cua_chu_go_dang_to_hop()
    {
        // "Điện tử, Đường ướt" với dấu là ký tự rời; ư, ơ ở "Đường" dựng sẵn, dấu huyền là ký tự rời
        const string name = "\u0110ie\u0302\u0323n tu\u031B\u0309, \u0110\u01B0\u01A1\u0300ng u\u031B\u01A1\u0301t";

        Assert.Equal("dien-tu-duong-uot", Category.Create(name).Slug);
    }

    [Fact]
    public void Slug_giu_so_va_doi_ky_tu_khac_thanh_gach()
    {
        Assert.Equal("tu-lanh-2-cua-300l-gia-re",
            Category.Create("  Tủ lạnh 2 cửa (300L) / giá rẻ!  ").Slug);
    }

    // ---------- Money ----------

    [Fact]
    public void Money_lam_tron_hai_so_le_cong_nhan_va_so_sanh_theo_gia_tri()
    {
        Assert.Equal(10.13m, Money.Of(10.125m, "usd").Amount);
        Assert.Equal(Money.Of(10m, "USD"), Money.Of(10.00m, "usd"));
        Assert.NotEqual(Money.Of(10m, "USD"), Money.Of(10m, "VND"));
        Assert.Equal(Money.Of(35m), Money.Of(10m).Multiply(3).Add(Money.Of(5m)));
        Assert.Equal(0m, Money.Zero().Amount);
    }

    [Fact]
    public void Money_khong_am_khong_thieu_loai_tien_khong_cong_hai_loai_tien()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Money.Of(-0.01m));
        Assert.Throws<ArgumentException>(() => Money.Of(1m, " "));
        Assert.Throws<InvalidOperationException>(() => Money.Of(1m, "VND").Add(Money.Of(1m, "USD")));
    }

    // ---------- Mã lỗi ----------

    [Fact]
    public void Ma_loi_va_loai_loi_cua_catalog_khong_doi()
    {
        var id = Guid.NewGuid();
        var errors = new[]
        {
            ProductErrors.NotFound(id), ProductErrors.SkuDuplicated("A"), ProductErrors.InvalidCategory,
            CategoryErrors.NotFound(id), CategoryErrors.NameDuplicated("A"), CategoryErrors.HasProducts
        };

        Assert.Equal(new[]
        {
            ("product.not_found", ErrorType.NotFound), ("product.sku_duplicated", ErrorType.Conflict),
            ("product.invalid_category", ErrorType.Validation), ("category.not_found", ErrorType.NotFound),
            ("category.name_duplicated", ErrorType.Conflict), ("category.has_products", ErrorType.Conflict)
        }, errors.Select(e => (e.Code, e.Type)));
    }
}
