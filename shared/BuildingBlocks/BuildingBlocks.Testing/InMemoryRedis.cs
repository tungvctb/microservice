using System.Collections.Concurrent;
using System.Text.Json;
using BuildingBlocks.Application.Caching;

namespace BuildingBlocks.Testing;

/// <summary>Thay cho RedisCacheService: cache trong bộ nhớ, có hạn dùng.</summary>
public sealed class InMemoryCacheService : ICacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, (string Json, DateTime ExpiresAtUtc)> _entries = new();

    public IReadOnlyCollection<string> Keys =>
        _entries.Where(e => e.Value.ExpiresAtUtc > DateTime.UtcNow).Select(e => e.Key).ToArray();

    public Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.ExpiresAtUtc > DateTime.UtcNow)
            return Task.FromResult(JsonSerializer.Deserialize<T>(entry.Json, JsonOptions));
        return Task.FromResult<T?>(default);
    }

    public Task SetAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken ct = default)
    {
        _entries[key] = (JsonSerializer.Serialize(value, JsonOptions), DateTime.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(10)));
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken ct = default)
    {
        _entries.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task RemoveByPrefixAsync(string prefix, CancellationToken ct = default)
    {
        foreach (var key in _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            _entries.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public async Task<T> GetOrSetAsync<T>(string key, Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null, CancellationToken ct = default)
    {
        var cached = await GetAsync<T>(key, ct);
        if (cached is not null) return cached;

        var value = await factory(ct);
        if (value is not null) await SetAsync(key, value, ttl, ct);
        return value;
    }
}

public enum LockBehavior
{
    /// <summary>Khóa hoạt động đúng: mỗi lúc một người giữ.</summary>
    Exclusive,

    /// <summary>Ai xin cũng được, như khi khóa Redis hết hạn hoặc bị xóa giữa chừng.</summary>
    AlwaysGranted,

    /// <summary>Không ai lấy được, như khi hết giờ chờ.</summary>
    NeverGranted
}

/// <summary>
/// Thay cho RedisDistributedLock trong một tiến trình. Bỏ qua hạn của khóa: test chạy nhanh hơn hạn đó nhiều.
/// </summary>
public sealed class InMemoryDistributedLock : IDistributedLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private int _granted;

    public LockBehavior Behavior { get; set; } = LockBehavior.Exclusive;

    /// <summary>Số lần đã cấp khóa, để test biết code có xin khóa hay không.</summary>
    public int GrantedCount => Volatile.Read(ref _granted);

    public async Task<IAsyncDisposable?> AcquireAsync(string resource, TimeSpan expiry, TimeSpan wait,
        CancellationToken ct = default)
    {
        switch (Behavior)
        {
            case LockBehavior.NeverGranted:
                return null;
            case LockBehavior.AlwaysGranted:
                Interlocked.Increment(ref _granted);
                return new Handle(null);
        }

        var semaphore = _locks.GetOrAdd(resource, _ => new SemaphoreSlim(1, 1));
        if (!await semaphore.WaitAsync(wait, ct)) return null;

        Interlocked.Increment(ref _granted);
        return new Handle(semaphore);
    }

    private sealed class Handle(SemaphoreSlim? semaphore) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) semaphore?.Release();
            return ValueTask.CompletedTask;
        }
    }
}
