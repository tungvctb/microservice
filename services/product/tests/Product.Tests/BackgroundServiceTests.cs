using BuildingBlocks.Infrastructure.Kafka;
using BuildingBlocks.Infrastructure.Outbox;
using BuildingBlocks.Testing;
using Product.Infrastructure.Persistence;

namespace Product.Tests;

/// <summary>
/// Các việc chạy nền phải được đăng ký, nếu không service vẫn chạy mà event không đi, không về. Catalog không nghe topic nào nên không có consumer.
/// </summary>
public sealed class BackgroundServiceTests(ProductFixture fixture) : IClassFixture<ProductFixture>
{
    [Fact]
    public void Viec_chay_nen_duoc_dang_ky_de_host_tu_chay()
    {
        var registered = fixture.Host.HostedServiceTypes;

        Assert.Contains(typeof(KafkaTopicProvisioner), registered);
        Assert.Contains(typeof(OutboxProcessor<ProductDbContext>), registered);
    }
}
