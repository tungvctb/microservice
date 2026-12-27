using System.Collections.Concurrent;
using BuildingBlocks.Application.Messaging;
using BuildingBlocks.Application.Security;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure.Kafka;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Testing;

/// <summary>Người đang gọi, thay cho CurrentUser đọc từ HttpContext. Mặc định là một khách đã đăng nhập.</summary>
public sealed class TestCurrentUser : ICurrentUser
{
    public TestCurrentUser() => Reset();

    public Guid? UserId { get; set; }
    public string? Email { get; set; }
    public IReadOnlyList<string> Roles { get; set; } = Array.Empty<string>();
    public string? CorrelationId { get; set; }
    public bool IsAuthenticated => UserId is not null;

    public void Reset()
    {
        UserId = Guid.NewGuid();
        Email = "khach@test.local";
        Roles = Array.Empty<string>();
        CorrelationId = null;
    }

    public void SignOut()
    {
        UserId = null;
        Email = null;
        Roles = Array.Empty<string>();
    }
}

/// <summary>Một lần consumer hỏi inbox "event này xử lý chưa".</summary>
public sealed record InboxCheck(Guid EventId, string ConsumerName, bool AlreadyProcessed);

/// <summary>Nhật ký các lần hỏi và ghi inbox, để test biết nhánh chống trùng có chạy thật hay không.</summary>
public sealed class InboxLog
{
    private readonly ConcurrentQueue<InboxCheck> _checks = new();
    private readonly ConcurrentQueue<Guid> _marked = new();

    public IReadOnlyList<InboxCheck> Checks => _checks.ToArray();
    public IReadOnlyList<Guid> Marked => _marked.ToArray();

    /// <summary>Số lần event này bị bỏ qua vì đã xử lý rồi.</summary>
    public int DuplicatesSkipped(Guid eventId) =>
        _checks.Count(c => c.EventId == eventId && c.AlreadyProcessed);

    internal void Add(InboxCheck check) => _checks.Enqueue(check);
    internal void AddMarked(Guid eventId) => _marked.Enqueue(eventId);
}

/// <summary>Bọc IInboxStore thật (EfInboxStore) để ghi lại từng lần gọi; không đổi kết quả.</summary>
internal sealed class RecordingInboxStore(IInboxStore inner, InboxLog log) : IInboxStore
{
    public async Task<bool> HasProcessedAsync(Guid eventId, string consumerName, CancellationToken ct)
    {
        var processed = await inner.HasProcessedAsync(eventId, consumerName, ct);
        log.Add(new InboxCheck(eventId, consumerName, processed));
        return processed;
    }

    public async Task MarkProcessedAsync(Guid eventId, string consumerName, string eventType, CancellationToken ct)
    {
        await inner.MarkProcessedAsync(eventId, consumerName, eventType, ct);
        log.AddMarked(eventId);
    }
}

/// <summary>Các event đã tới tay handler ghi nhận (RecordingHandler).</summary>
public sealed class HandledEvents
{
    private readonly ConcurrentQueue<IntegrationEvent> _events = new();

    public IReadOnlyList<IntegrationEvent> All => _events.ToArray();
    public int Count(Guid eventId) => _events.Count(e => e.EventId == eventId);

    internal void Add(IntegrationEvent @event) => _events.Enqueue(@event);
}

/// <summary>
/// Handler chỉ đếm, đăng ký thêm bên cạnh handler thật của service. Số lần đếm được là số lần
/// consumer thật sự gọi handler cho event đó.
/// </summary>
public sealed class RecordingHandler<TEvent>(HandledEvents handled) : IIntegrationEventHandler<TEvent>
    where TEvent : IntegrationEvent
{
    public Task HandleAsync(TEvent @event, CancellationToken ct)
    {
        handled.Add(@event);
        return Task.CompletedTask;
    }
}

/// <summary>Một dòng log từ mức Warning trở lên của service đang được test.</summary>
public sealed record CapturedLog(LogLevel Level, string Category, string Message, Exception? Exception)
{
    public override string ToString() =>
        $"[{Level}] {Category}: {Message}{(Exception is null ? "" : $" ({Exception.GetType().Name}: {Exception.Message})")}";
}

/// <summary>Giữ lại cảnh báo và lỗi mà service ghi ra, để khi test đỏ thì biết service đã gặp gì.</summary>
public sealed class CapturedLogs : ILoggerProvider
{
    private const int Limit = 200;
    private readonly ConcurrentQueue<CapturedLog> _entries = new();

    public IReadOnlyList<CapturedLog> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private void Add(CapturedLog entry)
    {
        _entries.Enqueue(entry);
        while (_entries.Count > Limit) _entries.TryDequeue(out _);
    }

    private sealed class Logger(CapturedLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            owner.Add(new CapturedLog(logLevel, category, formatter(state, exception), exception));
        }
    }
}

/// <summary>Chờ một điều kiện trở thành đúng, cho các việc chạy nền (outbox processor, consumer, job).</summary>
public static class Eventually
{
    public static async Task TrueAsync(Func<Task<bool>> condition, string because,
        TimeSpan? timeout = null, Func<string>? diagnostics = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));

        while (true)
        {
            if (await condition()) return;

            if (DateTime.UtcNow >= deadline)
            {
                var detail = diagnostics?.Invoke();
                Xunit.Assert.Fail($"Hết giờ chờ: {because}." +
                                  (string.IsNullOrEmpty(detail) ? "" : Environment.NewLine + detail));
            }

            await Task.Delay(100);
        }
    }
}
