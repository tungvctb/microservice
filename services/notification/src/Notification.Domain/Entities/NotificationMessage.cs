using BuildingBlocks.Core.Domain;
using BuildingBlocks.Core.Exceptions;
using Notification.Domain.Enums;

namespace Notification.Domain.Entities;

/// <summary>
/// Thông báo gửi tới 1 người dùng (RecipientId), tới mọi người có một vai trò (TargetRole),
/// hoặc tới tất cả khi cả hai đều null. Có RecipientId thì chỉ người đó thấy.
/// Lưu DB để người dùng đọc lại được lịch sử, không chỉ tồn tại trong lúc online.
/// </summary>
public sealed class NotificationMessage : AggregateRoot
{
    private NotificationMessage() { }

    public Guid? RecipientId { get; private set; }
    public string? TargetRole { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string Body { get; private set; } = string.Empty;
    public NotificationSeverity Severity { get; private set; } = NotificationSeverity.Info;
    public NotificationChannel Channel { get; private set; } = NotificationChannel.InApp;
    public string? Link { get; private set; }
    public Dictionary<string, string> Metadata { get; private set; } = new();
    public bool IsRead { get; private set; }
    public DateTime? ReadAtUtc { get; private set; }

    public bool IsBroadcast => RecipientId is null && TargetRole is null;

    public static NotificationMessage Create(Guid? recipientId, string title, string body,
        NotificationSeverity severity = NotificationSeverity.Info,
        string? link = null, Dictionary<string, string>? metadata = null,
        NotificationChannel channel = NotificationChannel.InApp, string? targetRole = null)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new DomainException("notification.title_required", "Tiêu đề không được rỗng.");

        return new NotificationMessage
        {
            RecipientId = recipientId,
            TargetRole = string.IsNullOrWhiteSpace(targetRole) ? null : targetRole.Trim(),
            Title = title.Trim(),
            Body = body.Trim(),
            Severity = severity,
            Link = link,
            Metadata = metadata ?? new Dictionary<string, string>(),
            Channel = channel
        };
    }

    /// <summary>
    /// Cùng luật với bộ lọc của repository: của mình; hoặc không có người nhận và là thông báo chung
    /// hay gửi cho một vai trò mình có.
    /// </summary>
    public bool IsVisibleTo(Guid userId, IReadOnlyCollection<string> roles) =>
        RecipientId is null ? TargetRole is null || roles.Contains(TargetRole) : RecipientId == userId;

    public void MarkAsRead()
    {
        if (IsRead) return;
        IsRead = true;
        ReadAtUtc = DateTime.UtcNow;
        Touch();
    }
}
