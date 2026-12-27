using Xunit;

namespace BuildingBlocks.Testing;

/// <summary>Kafka thật cho test, lấy từ biến môi trường ECOM_TEST_KAFKA (bootstrap servers). CI luôn đặt biến này.</summary>
public static class TestKafka
{
    public const string EnvVar = "ECOM_TEST_KAFKA";

    /// <summary>Broker của docker-compose.yml trên máy này. appsettings.json của mọi service cũng trỏ vào đây.</summary>
    public const int ComposePort = 9092;

    /// <summary>Broker của môi trường ecommerce DEV trên máy này.</summary>
    public const int DevPort = 8392;

    /// <summary>Chỉ hỏi biến có được đặt không; giá trị sai thì test phải đỏ chứ không bị bỏ qua.</summary>
    public static bool IsAvailable => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar));

    public static string BootstrapServers => Validate(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>Kiểm tra giá trị của ECOM_TEST_KAFKA. Tách riêng để test được mà không cần broker nào.</summary>
    public static string Validate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Chưa đặt biến môi trường {EnvVar}.");

        EnsureNotRealBroker(value, EnvVar);
        return value.Trim();
    }

    /// <summary>
    /// Từ chối broker mà service thật trên máy này đang nghe: test gửi event giả vào đó thì service thật xử lý luôn.
    /// </summary>
    public static void EnsureNotRealBroker(string bootstrapServers, string source)
    {
        var entries = bootstrapServers.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var (host, port) in entries.SelectMany(Readings))
        {
            if (port is ComposePort or DevPort && IsThisMachine(host))
                throw new InvalidOperationException(
                    $"{source} trỏ vào {(host.Length == 0 ? "localhost" : host)}:{port}, là Kafka mà service thật trên máy này đang dùng. " +
                    "Test từ chối chạy. Dùng một broker riêng cho test ở cổng khác, hoặc bỏ biến này để chạy với bus giả.");
        }
    }

    // Trong container, host.docker.internal là máy đang chạy Docker
    private static bool IsThisMachine(string host) =>
        host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase) || TestPostgres.IsThisMachine(host);

    // Các dạng Kafka nhận: host, host:port, [ipv6]:port, PLAINTEXT://host:port. Không ghi cổng là 9092.
    private static IEnumerable<(string Host, int Port)> Readings(string entry)
    {
        var protocol = entry.IndexOf("://", StringComparison.Ordinal);
        if (protocol >= 0) entry = entry[(protocol + 3)..];
        entry = entry.Split('/')[0];

        var colon = entry.LastIndexOf(':');
        var isIpv6WithoutPort = entry.EndsWith(']') || (!entry.Contains('[') && entry.Count(c => c == ':') > 1);

        if (colon < 0 || isIpv6WithoutPort) yield return (entry, ComposePort);

        // "::1:9092" không có ngoặc đọc được hai kiểu, nên xét cả kiểu có cổng ở cuối
        if (colon >= 0 && !entry.EndsWith(']'))
            yield return (entry[..colon], int.TryParse(entry[(colon + 1)..], out var port) ? port : ComposePort);
    }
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
