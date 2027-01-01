using System.Collections.Concurrent;
using System.Text.Json;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure.Kafka;

namespace BuildingBlocks.Testing;

/// <summary>Một message đã được gửi lên bus, đúng những gì KafkaProducer sẽ đưa cho broker.</summary>
public sealed record PublishedMessage(
    string Topic, string Key, string Payload, IReadOnlyDictionary<string, string> Headers)
{
    public string? EventType => Headers.GetValueOrDefault(KafkaProducer.EventTypeHeader);
    public string? CorrelationId => Headers.GetValueOrDefault(KafkaProducer.CorrelationHeader);
}

/// <summary>
/// Thay cho KafkaProducer khi không có broker: giữ lại message để test đọc và chuyển tiếp cho service nhận.
/// Có thể bật lỗi để thử nhánh gửi hỏng của OutboxProcessor.
/// </summary>
public sealed class InMemoryEventBus : IEventBus
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentQueue<PublishedMessage> _messages = new();
    private readonly ConcurrentDictionary<string, int> _keyFailures = new();
    private int _failuresLeft;
    private string _failureMessage = string.Empty;

    public IReadOnlyList<PublishedMessage> Messages => _messages.ToArray();

    public IReadOnlyList<PublishedMessage> MessagesFor(string key) =>
        _messages.Where(m => m.Key == key).ToArray();

    /// <summary>Số lần gửi kế tiếp sẽ ném lỗi như khi broker không nhận.</summary>
    public void FailNext(int times, string message = "Broker giả đang từ chối")
    {
        _failureMessage = message;
        Volatile.Write(ref _failuresLeft, times);
    }

    /// <summary>Như FailNext nhưng chỉ với message có key (AggregateId) này; key khác vẫn gửi được.</summary>
    public void FailFor(string key, int times = int.MaxValue, string message = "Broker giả đang từ chối")
    {
        _failureMessage = message;
        _keyFailures[key] = times;
    }

    public void StopFailing()
    {
        Volatile.Write(ref _failuresLeft, 0);
        _keyFailures.Clear();
    }

    public Task PublishAsync<TEvent>(TEvent @event, string topic, CancellationToken ct = default)
        where TEvent : IntegrationEvent
    {
        // Giống KafkaProducer.PublishAsync
        var payload = JsonSerializer.Serialize(@event, @event.GetType(), JsonOptions);
        var headers = new Dictionary<string, string> { [KafkaProducer.EventTypeHeader] = @event.EventType };
        if (@event.CorrelationId is not null) headers[KafkaProducer.CorrelationHeader] = @event.CorrelationId;

        return PublishRawAsync(topic, @event.AggregateId, payload, headers, ct);
    }

    public Task PublishRawAsync(string topic, string key, string payload,
        IDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _failuresLeft) > 0 && Interlocked.Decrement(ref _failuresLeft) >= 0)
            throw new InvalidOperationException(_failureMessage);

        if (_keyFailures.TryGetValue(key, out var left) && left > 0)
        {
            _keyFailures[key] = left - 1;
            throw new InvalidOperationException(_failureMessage);
        }

        _messages.Enqueue(new PublishedMessage(topic, key, payload,
            new Dictionary<string, string>(headers ?? new Dictionary<string, string>())));
        return Task.CompletedTask;
    }
}
