using BuildingBlocks.Infrastructure.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.Infrastructure.Outbox;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";
    public int PollingIntervalSeconds { get; set; } = 5;
    public int BatchSize { get; set; } = 50;
    /// <summary>Ngưỡng báo động: từ lần gửi lỗi thứ này, mỗi lần lỗi ghi log Error. Không giới hạn số lần thử.</summary>
    public int MaxRetryCount { get; set; } = 5;
    /// <summary>Thời gian chờ dài nhất giữa hai lần thử một dòng gửi lỗi.</summary>
    public int MaxRetryDelaySeconds { get; set; } = 300;
    /// <summary>
    /// Thời gian chờ tối đa cho một lần gửi. Đặt ở đây chứ không ở producer, vì producer còn dùng để đẩy
    /// event lỗi sang topic lỗi, nơi gửi hỏng là mất event.
    /// </summary>
    public int PublishTimeoutSeconds { get; set; } = 10;
}

/// <summary>
/// Quét bảng Outbox theo chu kỳ và publish lên Kafka. Message publish lỗi được thử lại mãi, giãn dần,
/// và các message sau của cùng aggregate chờ nó gửi xong để giữ đúng thứ tự.
/// </summary>
public sealed class OutboxProcessor<TContext>(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxOptions> options,
    ILogger<OutboxProcessor<TContext>> logger,
    TimeProvider timeProvider) : BackgroundService
    where TContext : DbContext, IIntegrationDbContext
{
    private readonly OutboxOptions _options = options.Value;

    // AggregateId đang chờ thử lại -> mốc lúc gửi lỗi và thời gian phải chờ. Chỉ giữ trong bộ nhớ: khởi động lại
    // thì thử ngay. Mốc lấy bằng GetTimestamp() nên giờ hệ thống bị chỉnh cũng không làm thử sớm hay muộn.
    private readonly Dictionary<string, (long FailedAt, TimeSpan Delay)> _retryAfter = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(_options.PollingIntervalSeconds);
        logger.LogInformation("Outbox processor khởi động (mỗi {Seconds}s, batch {Batch})",
            _options.PollingIntervalSeconds, _options.BatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PublishPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox processor gặp lỗi ở vòng lặp này");
            }

            await Task.Delay(interval, stoppingToken);
        }
    }

    private async Task PublishPendingAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        foreach (var (aggregateId, retry) in _retryAfter)
            if (timeProvider.GetElapsedTime(retry.FailedAt) >= retry.Delay) _retryAfter.Remove(aggregateId);
        var waiting = _retryAfter.Keys.ToList();

        // Loại aggregate đang chờ trước khi lấy batch, để dòng lỗi không chiếm hết lượt của aggregate khác
        var pending = await db.OutboxMessages
            .Where(m => m.ProcessedOnUtc == null && !waiting.Contains(m.AggregateId))
            .OrderBy(m => m.OccurredOnUtc)
            .Take(_options.BatchSize)
            .ToListAsync(ct);

        if (pending.Count == 0) return;

        foreach (var message in pending)
        {
            // Dòng trước của aggregate này vừa lỗi ở vòng này
            if (_retryAfter.ContainsKey(message.AggregateId)) continue;

            // Quá hạn chỉ là thôi chờ: message có thể vẫn nằm trong hàng của producer và ra sau, service nhận
            // bỏ bản lặp nhờ Inbox. Event kế tiếp của aggregate chỉ gửi khi lần thử lại đã xong.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_options.PublishTimeoutSeconds));

            try
            {
                var headers = new Dictionary<string, string> { [KafkaProducer.EventTypeHeader] = message.EventType };
                if (message.CorrelationId is not null)
                    headers[KafkaProducer.CorrelationHeader] = message.CorrelationId;

                await bus.PublishRawAsync(message.Topic, message.AggregateId, message.Payload, headers, timeout.Token);

                message.ProcessedOnUtc = DateTime.UtcNow;
                message.Error = null;
            }
            // Service đang dừng thì không tính là gửi lỗi
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var reason = ex is OperationCanceledException && timeout.IsCancellationRequested
                    ? $"quá {_options.PublishTimeoutSeconds} giây chưa gửi được"
                    : ex.Message;

                message.RetryCount++;
                message.Error = reason;
                _retryAfter[message.AggregateId] = (timeProvider.GetTimestamp(), RetryDelay(message.RetryCount));

                var level = message.RetryCount >= _options.MaxRetryCount ? LogLevel.Error : LogLevel.Warning;
                logger.Log(level, ex,
                    "Outbox message {EventType} ({EventId}) của {AggregateId} publish lỗi lần {Retry}: {Reason}",
                    message.EventType, message.EventId, message.AggregateId, message.RetryCount, reason);
            }
        }

        await db.SaveChangesAsync(ct);
        logger.LogDebug("Outbox: xử lý {Count} message", pending.Count);
    }

    /// <summary>PollingIntervalSeconds × 2^(retryCount − 1), tối đa MaxRetryDelaySeconds.</summary>
    private TimeSpan RetryDelay(int retryCount)
    {
        // Chặn số mũ: RetryCount tăng mãi, không để kết quả tràn
        var seconds = _options.PollingIntervalSeconds * Math.Pow(2, Math.Clamp(retryCount - 1, 0, 30));
        return TimeSpan.FromSeconds(Math.Min(seconds, _options.MaxRetryDelaySeconds));
    }
}
