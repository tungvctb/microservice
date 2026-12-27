using System.Text.Json;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Exceptions;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Infrastructure.Outbox;
using Xunit;

namespace BuildingBlocks.Testing;

/// <summary>Kiểm lỗi nghiệp vụ theo mã (code), không theo câu chữ.</summary>
public static class DomainAssert
{
    public static DomainException Throws(string expectedCode, Action action)
    {
        var exception = Assert.ThrowsAny<DomainException>(action);
        Assert.Equal(expectedCode, exception.Code);
        return exception;
    }

    public static async Task<DomainException> ThrowsAsync(string expectedCode, Func<Task> action)
    {
        var exception = await Assert.ThrowsAnyAsync<DomainException>(action);
        Assert.Equal(expectedCode, exception.Code);
        return exception;
    }

    /// <summary>Result phải thất bại với đúng mã và loại lỗi.</summary>
    public static void Failed(Result result, string expectedCode, ErrorType expectedType)
    {
        Assert.True(result.IsFailure, "Chờ một Result thất bại nhưng lại thành công.");
        Assert.Equal(expectedCode, result.Error.Code);
        Assert.Equal(expectedType, result.Error.Type);
    }

    public static void Succeeded(Result result) =>
        Assert.True(result.IsSuccess, result.IsFailure ? $"{result.Error.Code}: {result.Error.Message}" : null);
}

/// <summary>Đọc nội dung event từ dòng outbox hoặc message đã gửi, đúng kiểu JSON mà consumer dùng.</summary>
public static class EventPayloadExtensions
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static TEvent ReadAs<TEvent>(this OutboxMessage message) where TEvent : IntegrationEvent =>
        Read<TEvent>(message.Payload, message.EventType);

    public static TEvent ReadAs<TEvent>(this PublishedMessage message) where TEvent : IntegrationEvent =>
        Read<TEvent>(message.Payload, message.EventType);

    private static TEvent Read<TEvent>(string payload, string? eventType) where TEvent : IntegrationEvent
    {
        var @event = JsonSerializer.Deserialize<TEvent>(payload, JsonOptions);
        Assert.NotNull(@event);
        Assert.Equal(@event.EventType, eventType);
        return @event;
    }
}
