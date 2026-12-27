using BuildingBlocks.Testing;
using Inventory.Domain.Entities;
using Inventory.Domain.Enums;
using Inventory.Domain.Events;

namespace Inventory.Tests;

/// <summary>Vòng đời của một lần giữ chỗ: Pending rồi Committed, Released hoặc Expired. Không cần database.</summary>
public sealed class ReservationTests
{
    private static readonly Guid ProductA = Guid.NewGuid();
    private static readonly Guid ProductB = Guid.NewGuid();

    private static Reservation Pending(int ttlSeconds = 900)
    {
        var reservation = Reservation.Create(Guid.NewGuid(), new[] { (ProductA, 2), (ProductB, 1) }, ttlSeconds);
        reservation.ClearDomainEvents();
        return reservation;
    }

    [Fact]
    public void Tao_giu_cho_o_trang_thai_Pending_het_han_theo_ttl_va_phat_su_kien()
    {
        var orderId = Guid.NewGuid();
        var before = DateTime.UtcNow;

        var reservation = Reservation.Create(orderId, new[] { (ProductA, 2), (ProductB, 1) }, ttlSeconds: 60);

        Assert.Equal(orderId, reservation.OrderId);
        Assert.Equal(ReservationStatus.Pending, reservation.Status);
        Assert.InRange(reservation.ExpiresAtUtc, before.AddSeconds(60), DateTime.UtcNow.AddSeconds(60));
        Assert.Equal(new[] { (ProductA, 2), (ProductB, 1) },
            reservation.Lines.Select(l => (l.ProductId, l.Quantity)));
        Assert.All(reservation.Lines, l => Assert.Equal(reservation.Id, l.ReservationId));

        var raised = Assert.IsType<StockReservedDomainEvent>(Assert.Single(reservation.DomainEvents));
        Assert.Equal((orderId, reservation.Id), (raised.OrderId, raised.ReservationId));
        Assert.Equal(new[] { (ProductA, 2), (ProductB, 1) }, raised.Lines);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void Ttl_khong_duong_thi_dung_15_phut(int ttlSeconds)
    {
        var before = DateTime.UtcNow;

        var reservation = Reservation.Create(Guid.NewGuid(), new[] { (ProductA, 1) }, ttlSeconds);

        Assert.InRange(reservation.ExpiresAtUtc, before.AddSeconds(900), DateTime.UtcNow.AddSeconds(900));
    }

    [Fact]
    public void Khong_co_dong_hang_nao_bi_tu_choi()
    {
        DomainAssert.Throws("reservation.empty",
            () => Reservation.Create(Guid.NewGuid(), Array.Empty<(Guid, int)>(), 60));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Dong_hang_so_luong_khong_duong_bi_tu_choi(int quantity)
    {
        DomainAssert.Throws("reservation.invalid_quantity",
            () => Reservation.Create(Guid.NewGuid(), new[] { (ProductA, quantity) }, 60));
    }

    [Fact]
    public void Chot_chuyen_sang_Committed()
    {
        var reservation = Pending();

        reservation.Commit();

        Assert.Equal(ReservationStatus.Committed, reservation.Status);
        Assert.NotNull(reservation.CompletedAtUtc);
    }

    [Fact]
    public void Chot_hai_lan_bi_tu_choi()
    {
        var reservation = Pending();
        reservation.Commit();

        DomainAssert.Throws("reservation.invalid_state", reservation.Commit);
    }

    [Fact]
    public void Chot_sau_khi_da_nha_bi_tu_choi()
    {
        var reservation = Pending();
        reservation.Release("Khách hủy");

        DomainAssert.Throws("reservation.invalid_state", reservation.Commit);

        Assert.Equal(ReservationStatus.Released, reservation.Status);
    }

    [Fact]
    public void Nha_chuyen_sang_Released_ghi_ly_do_va_phat_su_kien()
    {
        var reservation = Pending();

        reservation.Release("Thanh toán thất bại");

        Assert.Equal(ReservationStatus.Released, reservation.Status);
        Assert.Equal("Thanh toán thất bại", reservation.Note);
        Assert.NotNull(reservation.CompletedAtUtc);
        var raised = Assert.IsType<StockReleasedDomainEvent>(Assert.Single(reservation.DomainEvents));
        Assert.Equal((reservation.OrderId, reservation.Id), (raised.OrderId, raised.ReservationId));
    }

    [Fact]
    public void Nha_hai_lan_chi_co_tac_dung_mot_lan()
    {
        var reservation = Pending();
        reservation.Release("Lần đầu");

        reservation.Release("Lần hai");

        Assert.Equal("Lần đầu", reservation.Note);
        Assert.Single(reservation.DomainEvents);
    }

    [Fact]
    public void Nha_sau_khi_da_chot_khong_doi_gi()
    {
        var reservation = Pending();
        reservation.Commit();

        reservation.Release("Muộn rồi");

        Assert.Equal(ReservationStatus.Committed, reservation.Status);
        Assert.Null(reservation.Note);
        Assert.Empty(reservation.DomainEvents);
    }

    [Fact]
    public void Danh_dau_het_han_chuyen_sang_Expired_va_phat_su_kien_nha_hang()
    {
        var reservation = Pending();

        reservation.MarkExpired();
        reservation.MarkExpired();   // gọi lại không có tác dụng

        Assert.Equal(ReservationStatus.Expired, reservation.Status);
        Assert.Equal("Hết hạn giữ chỗ", reservation.Note);
        Assert.IsType<StockReleasedDomainEvent>(Assert.Single(reservation.DomainEvents));
    }

    [Fact]
    public void Danh_dau_het_han_sau_khi_da_chot_khong_doi_gi()
    {
        var reservation = Pending();
        reservation.Commit();

        reservation.MarkExpired();

        Assert.Equal(ReservationStatus.Committed, reservation.Status);
        Assert.Empty(reservation.DomainEvents);
    }

    [Fact]
    public async Task Qua_han_ma_con_Pending_thi_IsExpired()
    {
        var expiring = Pending(ttlSeconds: 1);
        var committed = Pending(ttlSeconds: 1);
        committed.Commit();
        Assert.False(expiring.IsExpired);

        await Task.Delay(1200);

        Assert.True(expiring.IsExpired);
        Assert.False(committed.IsExpired);   // đã chốt thì không còn gì để hết hạn
    }
}
