using BuildingBlocks.Testing;
using Product.Infrastructure.Persistence;

namespace Product.Tests;

/// <summary>Lớp chặn của bộ test: không bao giờ gửi event vào Kafka mà service thật trên máy này đang nghe.</summary>
public sealed class TestKafkaGuardTests
{
    [Theory]
    [InlineData("localhost:9092")]                 // docker-compose.yml
    [InlineData("127.0.0.1:9092")]
    [InlineData("[::1]:9092")]
    [InlineData("::1:9092")]
    [InlineData("0.0.0.0:9092")]
    [InlineData("localhost")]                      // không ghi cổng là 9092
    [InlineData("::1")]
    [InlineData("PLAINTEXT://LOCALHOST:9092")]
    [InlineData("127.0.0.1:18392, localhost:9092")]
    [InlineData("localhost:8392")]                 // ecommerce DEV
    [InlineData("127.0.0.1:8392")]
    [InlineData("[::1]:8392")]
    [InlineData("host.docker.internal:8392")]
    public void Tu_choi_Kafka_ma_service_that_dang_nghe(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => TestKafka.Validate(value));
        Assert.Contains("Test từ chối chạy", error.Message);
    }

    [Theory]
    [InlineData("kafka:29092")]        // CI
    [InlineData("127.0.0.1:18392")]
    [InlineData("[::1]:18392")]
    [InlineData("192.0.2.1:9092")]     // máy khác: chỉ broker của máy này bị cấm
    public void Chap_nhan_broker_danh_cho_test(string value)
    {
        Assert.Equal(value, TestKafka.Validate($" {value} "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Thieu_bien_thi_loi_kem_ten_bien(string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => TestKafka.Validate(value));
        Assert.Contains(TestKafka.EnvVar, error.Message);
    }

    [Fact]
    public async Task Host_test_cung_tu_choi_khi_duoc_dua_thang_dia_chi_do()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ServiceTestHost<ProductDbContext>.StartAsync("product", (_, _) => { },
                new ServiceTestHostOptions { KafkaBootstrapServers = "localhost:9092" }));

        Assert.Contains("Test từ chối chạy", error.Message);
    }
}
