namespace BuildingBlocks.Application.Messaging;

/// <summary>Lỗi tạm thời khi xử lý event (ví dụ chưa lấy được khóa): thử lại là được.</summary>
public sealed class RetryableEventException(string message) : Exception(message);
