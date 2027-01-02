using System.Text.Json;
using BuildingBlocks.Infrastructure.Web;
using Payment.Domain.Enums;

namespace Payment.Tests;

/// <summary>Bộ đọc enum của HTTP: đọc chặt, còn ghi thì như bộ có sẵn.</summary>
public sealed class StrictEnumConverterTests
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new StrictEnumConverter() } };

    [Theory]
    [InlineData("\"notCollected\"")]
    [InlineData("\"CANCELLED\"")]
    public void Khong_phan_biet_hoa_thuong(string json)
    {
        if (json.Contains("otCollected"))
            Assert.Equal(RefundStatus.NotCollected, JsonSerializer.Deserialize<RefundStatus?>(json, Options));
        else
            Assert.Equal(PaymentStatus.Cancelled, JsonSerializer.Deserialize<PaymentStatus>(json, Options));
    }

    [Fact]
    public void Ghi_ten_con_gia_tri_la_trong_du_lieu_cu_van_ghi_ra_so_chu_khong_loi()
    {
        Assert.Equal("\"Captured\"", JsonSerializer.Serialize(PaymentStatus.Captured, Options));
        Assert.Equal("99", JsonSerializer.Serialize((PaymentStatus)99, Options));
    }
}
