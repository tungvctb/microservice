using BuildingBlocks.Testing;

namespace Product.Tests;

/// <summary>Lớp chặn của bộ test: không bao giờ được chạy vào PostgreSQL thật (cổng 5432 của máy này).</summary>
public sealed class TestPostgresGuardTests
{
    [Theory]
    [InlineData("Host=localhost;Port=5432;Username=postgres")]
    [InlineData("Host=127.0.0.1;Username=postgres")]          // không ghi cổng là 5432
    [InlineData("Host=::1;Port=5432;Username=postgres")]
    [InlineData("Host=0.0.0.0;Port=5432;Username=postgres")]
    [InlineData("Host=may-khac.invalid,localhost;Port=5432;Username=postgres")]
    [InlineData("Host=localhost:5432;Port=56000;Username=postgres")]
    public void Tu_choi_PostgreSQL_that_cua_may_nay(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => TestPostgres.Validate(value));
        Assert.Contains("Test từ chối chạy", error.Message);
    }

    [Fact]
    public void Tu_choi_ten_va_dia_chi_mang_cua_chinh_may_nay()
    {
        Assert.True(TestPostgres.IsThisMachine(Environment.MachineName));
        Assert.True(TestPostgres.IsThisMachine("LOCALHOST"));
        Assert.True(TestPostgres.IsThisMachine("127.0.0.2"));
        Assert.False(TestPostgres.IsThisMachine("192.0.2.1"));   // dải dành cho tài liệu, không máy nào có
    }

    [Theory]
    [InlineData(null, "pwsh test.ps1")]
    [InlineData("  ", "pwsh test.ps1")]
    [InlineData("Host=127.0.0.1;Port=56123;Database=product_db", "Database=")]
    [InlineData("khong phai chuoi ket noi", "không phải chuỗi kết nối")]
    public void Thieu_hoac_sai_bien_thi_loi_kem_chi_dan(string? value, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() => TestPostgres.Validate(value));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Chap_nhan_PostgreSQL_tam_o_cong_khac()
    {
        Assert.Equal(56123, TestPostgres.Validate("Host=127.0.0.1;Port=56123;Username=postgres").Port);
    }
}
