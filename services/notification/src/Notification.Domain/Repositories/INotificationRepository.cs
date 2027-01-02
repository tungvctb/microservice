using BuildingBlocks.Core.Pagination;
using Notification.Domain.Entities;
using Notification.Domain.Enums;

namespace Notification.Domain.Repositories;

public sealed record NotificationFilter : PageRequest
{
    public Guid? RecipientId { get; init; }
    /// <summary>Vai trò của người xem, để lấy thông báo gửi cho vai trò.</summary>
    public IReadOnlyCollection<string> Roles { get; init; } = Array.Empty<string>();
    public bool? IsRead { get; init; }
    public NotificationSeverity? Severity { get; init; }
    public bool IncludeBroadcast { get; init; } = true;
}

public interface INotificationRepository
{
    Task<NotificationMessage?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<PagedResult<NotificationMessage>> SearchAsync(NotificationFilter filter, CancellationToken ct = default);
    Task<int> CountUnreadAsync(Guid userId, IReadOnlyCollection<string> roles, CancellationToken ct = default);
    /// <summary>Đánh dấu thông báo riêng và thông báo của vai trò. Thông báo chung giữ nguyên.</summary>
    Task<int> MarkAllAsReadAsync(Guid userId, IReadOnlyCollection<string> roles, CancellationToken ct = default);
    void Add(NotificationMessage notification);
    void Remove(NotificationMessage notification);
}
