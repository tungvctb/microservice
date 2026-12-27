using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Npgsql;

namespace BuildingBlocks.Testing;

/// <summary>
/// Máy chủ PostgreSQL của test, lấy từ biến môi trường ECOM_TEST_PG (chuỗi kết nối KHÔNG có Database).
/// Thiếu biến thì ném lỗi kèm chỉ dẫn: test cần DB phải đỏ, không lặng lẽ bỏ qua.
/// </summary>
public static class TestPostgres
{
    public const string EnvVar = "ECOM_TEST_PG";

    /// <summary>Cổng của PostgreSQL cài sẵn trên máy dev. appsettings.json của mọi service cũng trỏ vào đây.</summary>
    public const int RealDatabasePort = 5432;

    public static NpgsqlConnectionStringBuilder Server() =>
        Validate(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>Kiểm tra giá trị của ECOM_TEST_PG. Tách riêng để test được mà không cần máy chủ nào.</summary>
    public static NpgsqlConnectionStringBuilder Validate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"Chưa đặt biến môi trường {EnvVar}. Cách chạy dễ nhất: pwsh test.ps1 ở gốc repo (tự dựng PostgreSQL tạm). " +
                "Hoặc trỏ tới một máy chủ PostgreSQL dùng riêng cho test, không có Database=, ví dụ: " +
                $"{EnvVar}='Host=127.0.0.1;Port=56123;Username=postgres'. " +
                "Test tạo rồi xóa các database ecomtest_* trên máy chủ đó.");

        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(value);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"{EnvVar} không phải chuỗi kết nối PostgreSQL hợp lệ: {ex.Message}");
        }

        if (!string.IsNullOrEmpty(builder.Database))
            throw new InvalidOperationException(
                $"{EnvVar} không được có Database=: mỗi lớp test tự tạo database riêng tên ecomtest_*.");

        EnsureNotRealDatabase(builder, EnvVar);
        return builder;
    }

    /// <summary>Từ chối máy chủ là chính máy này ở cổng 5432: đó là DB thật, test không được đụng vào.</summary>
    public static void EnsureNotRealDatabase(NpgsqlConnectionStringBuilder builder, string source)
    {
        var hosts = (builder.Host ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);

        foreach (var entry in hosts)
        {
            var (host, port) = SplitHostAndPort(entry, builder.Port);
            if (port == RealDatabasePort && IsThisMachine(host))
                throw new InvalidOperationException(
                    $"{source} trỏ vào {(host.Length == 0 ? "localhost" : host)}:{port}, là PostgreSQL thật của máy này. " +
                    "Test từ chối chạy. Dùng pwsh test.ps1 (PostgreSQL tạm ở cổng khác) hoặc một máy chủ test riêng.");
        }
    }

    // Npgsql cho phép ghi "host:port" ngay trong Host khi có nhiều máy chủ
    private static (string Host, int Port) SplitHostAndPort(string entry, int defaultPort)
    {
        var colon = entry.LastIndexOf(':');
        var isBareIpv6 = entry.Count(c => c == ':') > 1 && !entry.Contains(']');
        if (colon > 0 && !isBareIpv6 && int.TryParse(entry[(colon + 1)..], out var port))
            return (entry[..colon], port);
        return (entry, defaultPort);
    }

    public static bool IsThisMachine(string host)
    {
        host = host.Trim().TrimStart('[').TrimEnd(']');

        // Rỗng là localhost theo mặc định của Npgsql; bắt đầu bằng / là unix socket của chính máy này
        if (host.Length == 0 || host == "." || host.StartsWith('/')) return true;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return true;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = new[] { literal };
        }
        else
        {
            try { addresses = Dns.GetHostAddresses(host); }
            catch (SocketException) { return false; }   // tên không phân giải được thì không phải máy này
        }

        var own = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => Normalize(a.Address))
            .ToHashSet();

        return addresses.Select(Normalize).Any(a =>
            IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any) || own.Contains(a));
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}

/// <summary>Một database riêng, tên ngẫu nhiên, tạo lúc lớp test bắt đầu và xóa khi xong.</summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly string _serverConnectionString;
    private bool _dropped;

    private TestDatabase(string name, string connectionString, string serverConnectionString)
    {
        Name = name;
        ConnectionString = connectionString;
        _serverConnectionString = serverConnectionString;
    }

    public string Name { get; }
    public string ConnectionString { get; }

    /// <param name="label">Tên ngắn của service, chỉ để nhìn tên database biết của ai.</param>
    public static async Task<TestDatabase> CreateAsync(string label)
    {
        var server = TestPostgres.Server();
        var name = $"ecomtest_{label.ToLowerInvariant()}_{Guid.NewGuid():N}";

        var admin = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = "postgres", Pooling = false };
        var target = new NpgsqlConnectionStringBuilder(server.ConnectionString)
        {
            Database = name,
            IncludeErrorDetail = true,
            MaxPoolSize = 30
        };

        await ExecuteAsync(admin.ConnectionString, $"CREATE DATABASE \"{name}\"");
        return new TestDatabase(name, target.ConnectionString, admin.ConnectionString);
    }

    /// <summary>
    /// Số kết nối đang chờ khóa, để test biết các thao tác chạy cùng lúc đã đọc xong và tới lượt ghi.
    /// Dùng kết nối riêng: trong một giao dịch, pg_stat_activity giữ nguyên ảnh chụp của lần đọc đầu.
    /// </summary>
    public async Task<long> WaitingOnLockAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        if (_dropped) return;
        _dropped = true;

        await using (var pooled = new NpgsqlConnection(ConnectionString))
            NpgsqlConnection.ClearPool(pooled);

        await ExecuteAsync(_serverConnectionString, $"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
