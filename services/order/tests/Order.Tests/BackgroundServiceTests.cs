using BuildingBlocks.Infrastructure.Kafka;
using BuildingBlocks.Infrastructure.Outbox;
using BuildingBlocks.Testing;
using Order.Infrastructure.Persistence;

namespace Order.Tests;

/// <summary>
/// Các việc chạy nền phải được đăng ký, nếu không service vẫn chạy mà event không đi, không về.
/// </summary>
public sealed class BackgroundServiceTests(OrderFixture fixture) : IClassFixture<OrderFixture>
{
    [Fact]
    public void Viec_chay_nen_duoc_dang_ky_de_host_tu_chay()
    {
        var registered = fixture.Host.HostedServiceTypes;

        Assert.Contains(typeof(KafkaTopicProvisioner), registered);
        Assert.Contains(typeof(OutboxProcessor<OrderDbContext>), registered);
        Assert.Contains(typeof(KafkaConsumerService), registered);
    }
}
