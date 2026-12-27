using Xunit;

namespace BuildingBlocks.Testing;

/// <summary>Kafka thật cho test, lấy từ biến môi trường ECOM_TEST_KAFKA (bootstrap servers). CI luôn đặt biến này.</summary>
public static class TestKafka
{
    public const string EnvVar = "ECOM_TEST_KAFKA";

    public static string? BootstrapServers =>
        Environment.GetEnvironmentVariable(EnvVar) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    public static bool IsAvailable => BootstrapServers is not null;
}

/// <summary>Test cần Kafka thật. Không có ECOM_TEST_KAFKA thì bị bỏ qua, lý do hiện trong kết quả test.</summary>
public sealed class KafkaFactAttribute : FactAttribute
{
    public KafkaFactAttribute()
    {
        if (!TestKafka.IsAvailable)
            Skip = $"Chưa đặt {TestKafka.EnvVar} (bootstrap servers của một Kafka dùng cho test, ví dụ 127.0.0.1:18392). " +
                   "Luồng này vẫn được test qua bus giả ở test bên cạnh; CI luôn đặt biến này.";
    }
}
