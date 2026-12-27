using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Order.Domain.Entities;
using Order.Domain.Enums;
using Order.Domain.Errors;
using Order.Domain.Events;
using Order.Domain.ValueObjects;

namespace Order.Tests;

/// <summary>Luật chuyển trạng thái của đơn hàng và sự kiện phát ra. Không cần database.</summary>
public sealed class OrderAggregateTests
{
    private static readonly Guid Customer = Guid.NewGuid();

    private static ShippingAddress Address() =>
        ShippingAddress.Create("Nguyễn Văn A", "0901234567", "1 Lê Lợi", "Bến Nghé", "Quận 1", "TP HCM");

    private static OrderAggregate NewOrder() =>
        OrderAggregate.Create(Customer, "khach@test.local", Address(), PaymentMethodType.Cod);

    /// <summary>Đơn một dòng 2 x 150.000, đã đưa tới trạng thái yêu cầu.</summary>
    private static OrderAggregate OrderIn(OrderStatus status)
    {
        var order = NewOrder();
        order.AddLine(Guid.NewGuid(), "SKU-1", "Áo", 2, 150_000m, "VND");
        if (status == OrderStatus.Pending) return order;

        order.MarkStockReserved(Guid.NewGuid());
        if (status == OrderStatus.Cancelled) order.Cancel("Khách hủy");
        if (status is OrderStatus.Confirmed or OrderStatus.Shipped or OrderStatus.Completed)
            order.MarkPaid(Guid.NewGuid(), "TX-1");
        if (status is OrderStatus.Shipped or OrderStatus.Completed) order.MarkShipped();
        if (status == OrderStatus.Completed) order.Complete();

        Assert.Equal(status, order.Status);
        order.ClearDomainEvents();
        return order;
    }

    // ---------- Tạo đơn và dòng hàng ----------

    [Fact]
    public void Don_moi_o_trang_thai_Pending_tong_tien_0_va_co_ma_don()
    {
        var order = NewOrder();

        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(Customer, order.CustomerId);
        Assert.Equal((0m, "VND"), (order.TotalAmount.Amount, order.TotalAmount.Currency));
        Assert.Matches(@"^ORD-\d{8}-\d{6}$", order.OrderNumber);
        Assert.Empty(order.Lines);
        Assert.Empty(order.DomainEvents);
    }

    [Fact]
    public void Don_khong_co_khach_hang_bi_tu_choi()
    {
        DomainAssert.Throws("order.customer_required",
            () => OrderAggregate.Create(Guid.Empty, "a@test.local", Address(), PaymentMethodType.Cod));
    }

    [Fact]
    public void Them_dong_hang_thi_tong_tien_tinh_lai()
    {
        var order = NewOrder();

        order.AddLine(Guid.NewGuid(), "SKU-1", "Áo", 2, 150_000m, "VND");
        order.AddLine(Guid.NewGuid(), "SKU-2", "Quần", 1, 99_990.5m, "VND");

        Assert.Equal(399_990.5m, order.TotalAmount.Amount);
        Assert.Equal(new[] { 300_000m, 99_990.5m }, order.Lines.Select(l => l.LineTotal.Amount));
        Assert.All(order.Lines, l => Assert.Equal(order.Id, l.OrderId));
    }

    [Fact]
    public void Them_trung_san_pham_bi_tu_choi()
    {
        var order = NewOrder();
        var productId = Guid.NewGuid();
        order.AddLine(productId, "SKU-1", "Áo", 1, 100m, "VND");

        DomainAssert.Throws("order.duplicate_line", () => order.AddLine(productId, "SKU-1", "Áo", 1, 100m, "VND"));

        Assert.Single(order.Lines);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void Dong_hang_so_luong_khong_duong_bi_tu_choi(int quantity)
    {
        var order = NewOrder();

        DomainAssert.Throws("order.invalid_quantity",
            () => order.AddLine(Guid.NewGuid(), "SKU-1", "Áo", quantity, 100m, "VND"));

        Assert.Empty(order.Lines);
    }

    [Theory]
    [InlineData(OrderStatus.AwaitingPayment)]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled)]
    public void Khong_sua_duoc_dong_hang_khi_don_da_qua_Pending(OrderStatus status)
    {
        var order = OrderIn(status);

        DomainAssert.Throws("order.immutable",
            () => order.AddLine(Guid.NewGuid(), "SKU-9", "Thêm", 1, 100m, "VND"));

        Assert.Equal(300_000m, order.TotalAmount.Amount);
    }

    // ---------- Giữ chỗ xong ----------

    [Fact]
    public void Giu_cho_xong_thi_cho_thanh_toan_va_phat_OrderPlaced_du_thong_tin()
    {
        var order = NewOrder();
        var productId = Guid.NewGuid();
        order.AddLine(productId, "SKU-1", "Áo", 2, 150_000m, "VND");
        var reservationId = Guid.NewGuid();

        order.MarkStockReserved(reservationId);

        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
        Assert.Equal(reservationId, order.ReservationId);

        var placed = Assert.IsType<OrderPlacedDomainEvent>(Assert.Single(order.DomainEvents));
        Assert.Equal((order.Id, order.OrderNumber, Customer, "khach@test.local", 300_000m, "VND", "Cod"),
            (placed.OrderId, placed.OrderNumber, placed.CustomerId, placed.CustomerEmail,
                placed.TotalAmount, placed.Currency, placed.PaymentMethod));
        Assert.Equal((productId, "SKU-1", "Áo", 2, 150_000m), Assert.Single(placed.Lines));
    }

    [Fact]
    public void Don_khong_co_dong_hang_khong_duoc_chuyen_sang_cho_thanh_toan()
    {
        var order = NewOrder();

        DomainAssert.Throws("order.empty", () => order.MarkStockReserved(Guid.NewGuid()));

        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Empty(order.DomainEvents);
    }

    [Fact]
    public void Giu_cho_hai_lan_bi_tu_choi_va_khong_phat_them_su_kien()
    {
        var order = OrderIn(OrderStatus.AwaitingPayment);
        var reservationId = order.ReservationId;

        DomainAssert.Throws("order.invalid_state", () => order.MarkStockReserved(Guid.NewGuid()));

        Assert.Equal(reservationId, order.ReservationId);
        Assert.Empty(order.DomainEvents);
    }

    // ---------- Thanh toán ----------

    [Fact]
    public void Thanh_toan_xong_thi_xac_nhan_don_va_phat_OrderConfirmed()
    {
        var order = OrderIn(OrderStatus.AwaitingPayment);
        var paymentId = Guid.NewGuid();

        order.MarkPaid(paymentId, "TX-9");

        Assert.Equal(OrderStatus.Confirmed, order.Status);
        Assert.Equal((paymentId, "TX-9"), (order.PaymentId, order.PaymentRef));
        Assert.NotNull(order.ConfirmedAtUtc);
        var confirmed = Assert.IsType<OrderConfirmedDomainEvent>(Assert.Single(order.DomainEvents));
        Assert.Equal((order.Id, order.OrderNumber, Customer, 300_000m),
            (confirmed.OrderId, confirmed.OrderNumber, confirmed.CustomerId, confirmed.TotalAmount));
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Completed)]
    public void Bao_thanh_toan_lai_cho_don_da_xac_nhan_thi_khong_doi_gi(OrderStatus status)
    {
        var order = OrderIn(status);
        var paymentId = order.PaymentId;

        order.MarkPaid(Guid.NewGuid(), "TX-KHAC");

        Assert.Equal(status, order.Status);
        Assert.Equal((paymentId, "TX-1"), (order.PaymentId, order.PaymentRef));
        Assert.Empty(order.DomainEvents);
    }

    [Theory]
    [InlineData(OrderStatus.Pending)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Shipped)]
    public void Chi_don_dang_cho_thanh_toan_moi_duoc_xac_nhan(OrderStatus status)
    {
        var order = OrderIn(status);

        DomainAssert.Throws("order.invalid_state", () => order.MarkPaid(Guid.NewGuid(), "TX-9"));

        Assert.Equal(status, order.Status);
        Assert.Empty(order.DomainEvents);
    }

    // ---------- Giao hàng và hoàn tất ----------

    [Fact]
    public void Don_da_xac_nhan_thi_giao_duoc()
    {
        var order = OrderIn(OrderStatus.Confirmed);

        order.MarkShipped();

        Assert.Equal(OrderStatus.Shipped, order.Status);
    }

    [Theory]
    [InlineData(OrderStatus.Pending)]
    [InlineData(OrderStatus.AwaitingPayment)]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Cancelled)]
    public void Chua_xac_nhan_thi_khong_giao_duoc(OrderStatus status)
    {
        var order = OrderIn(status);

        DomainAssert.Throws("order.invalid_state", order.MarkShipped);

        Assert.Equal(status, order.Status);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Shipped)]
    public void Hoan_tat_don_da_xac_nhan_hoac_da_giao_va_phat_OrderCompleted(OrderStatus status)
    {
        var order = OrderIn(status);

        order.Complete();

        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.NotNull(order.CompletedAtUtc);
        var completed = Assert.IsType<OrderCompletedDomainEvent>(Assert.Single(order.DomainEvents));
        Assert.Equal((order.Id, order.OrderNumber, Customer),
            (completed.OrderId, completed.OrderNumber, completed.CustomerId));
    }

    [Theory]
    [InlineData(OrderStatus.Pending)]
    [InlineData(OrderStatus.AwaitingPayment)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Completed)]
    public void Chua_thanh_toan_hoac_da_hoan_tat_thi_khong_hoan_tat_duoc(OrderStatus status)
    {
        var order = OrderIn(status);

        DomainAssert.Throws("order.invalid_state", order.Complete);

        Assert.Equal(status, order.Status);
        Assert.Empty(order.DomainEvents);
    }

    // ---------- Hủy ----------

    [Theory]
    [InlineData(OrderStatus.Pending)]
    [InlineData(OrderStatus.AwaitingPayment)]
    [InlineData(OrderStatus.Confirmed)]
    public void Huy_don_ghi_ly_do_va_phat_OrderCancelled_kem_ma_giu_cho(OrderStatus status)
    {
        var order = OrderIn(status);

        order.Cancel("Khách đổi ý");

        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal("Khách đổi ý", order.CancellationReason);
        var cancelled = Assert.IsType<OrderCancelledDomainEvent>(Assert.Single(order.DomainEvents));
        // Inventory dựa vào mã giữ chỗ trong event để nhả hàng; đơn chưa giữ chỗ thì là null
        Assert.Equal((order.Id, Customer, "Khách đổi ý", order.ReservationId),
            (cancelled.OrderId, cancelled.CustomerId, cancelled.Reason, cancelled.ReservationId));
        Assert.Equal(status == OrderStatus.Pending, cancelled.ReservationId is null);
    }

    [Fact]
    public void Huy_hai_lan_chi_co_tac_dung_mot_lan()
    {
        var order = OrderIn(OrderStatus.AwaitingPayment);
        order.Cancel("Lần đầu");

        order.Cancel("Lần hai");

        Assert.Equal("Lần đầu", order.CancellationReason);
        Assert.Single(order.DomainEvents);
    }

    [Theory]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    public void Don_da_giao_hoac_hoan_tat_thi_khong_huy_duoc(OrderStatus status)
    {
        var order = OrderIn(status);

        DomainAssert.Throws("order.cannot_cancel", () => order.Cancel("Muộn rồi"));

        Assert.Equal(status, order.Status);
        Assert.Null(order.CancellationReason);
        Assert.Empty(order.DomainEvents);
    }

    // ---------- Địa chỉ giao hàng và mã lỗi ----------

    [Theory]
    [InlineData("", "0901234567", "1 Lê Lợi", "address.recipient_required")]
    [InlineData("A", " ", "1 Lê Lợi", "address.phone_required")]
    [InlineData("A", "0901234567", "", "address.street_required")]
    public void Dia_chi_thieu_truong_bat_buoc_bi_tu_choi(string recipient, string phone, string street, string code)
    {
        DomainAssert.Throws(code, () => ShippingAddress.Create(recipient, phone, street, "P1", "Q1", "HCM"));
    }

    [Fact]
    public void Dia_chi_cat_khoang_trang_va_so_sanh_theo_gia_tri_khong_tinh_ghi_chu()
    {
        var a = ShippingAddress.Create("  Nguyễn Văn A ", " 0901234567 ", " 1 Lê Lợi ", "P1", "Q1", "HCM", " gọi trước ");
        var b = ShippingAddress.Create("Nguyễn Văn A", "0901234567", "1 Lê Lợi", "P1", "Q1", "HCM");
        var other = ShippingAddress.Create("Nguyễn Văn A", "0901234567", "2 Lê Lợi", "P1", "Q1", "HCM");

        Assert.Equal(("Nguyễn Văn A", "0901234567", "1 Lê Lợi", "gọi trước"), (a.RecipientName, a.Phone, a.Street, a.Note));
        Assert.Equal(b, a);
        Assert.NotEqual(other, a);
        Assert.Equal("1 Lê Lợi, P1, Q1, HCM", a.FullAddress);
    }

    [Fact]
    public void Ma_loi_va_loai_loi_cua_don_hang_khong_doi()
    {
        var id = Guid.NewGuid();

        Assert.Equal(("order.not_found", ErrorType.NotFound), (OrderErrors.NotFound(id).Code, OrderErrors.NotFound(id).Type));
        Assert.Equal(("order.product_invalid", ErrorType.Validation),
            (OrderErrors.ProductValidationFailed("x").Code, OrderErrors.ProductValidationFailed("x").Type));
        Assert.Equal(("order.out_of_stock", ErrorType.Conflict), (OrderErrors.OutOfStock("x").Code, OrderErrors.OutOfStock("x").Type));
        Assert.Equal(("order.catalog_unavailable", ErrorType.Failure),
            (OrderErrors.CatalogUnavailable("x").Code, OrderErrors.CatalogUnavailable("x").Type));
        Assert.Equal(("order.inventory_unavailable", ErrorType.Failure),
            (OrderErrors.InventoryUnavailable("x").Code, OrderErrors.InventoryUnavailable("x").Type));
        Assert.Equal(("order.forbidden", ErrorType.Forbidden), (OrderErrors.Forbidden.Code, OrderErrors.Forbidden.Type));
    }
}
