using System.Linq.Expressions;
using BuildingBlocks.Core.Pagination;
using BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Notification.Domain.Entities;
using Notification.Domain.Repositories;

namespace Notification.Infrastructure.Persistence.Repositories;

public sealed class NotificationRepository(NotificationDbContext db) : INotificationRepository
{
    public Task<NotificationMessage?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        db.Notifications.FirstOrDefaultAsync(n => n.Id == id, ct);

    public async Task<PagedResult<NotificationMessage>> SearchAsync(NotificationFilter filter,
        CancellationToken ct = default)
    {
        var query = db.Notifications.AsNoTracking().AsQueryable();

        if (filter.RecipientId.HasValue)
        {
            query = filter.IncludeBroadcast
                ? query.Where(VisibleTo(filter.RecipientId.Value, filter.Roles))
                : query.Where(n => n.RecipientId == filter.RecipientId);
        }

        query = query
            .WhereIf(filter.IsRead.HasValue, n => n.IsRead == filter.IsRead!.Value)
            .WhereIf(filter.Severity.HasValue, n => n.Severity == filter.Severity!.Value);

        return await query.OrderByDescending(n => n.CreatedAtUtc).ToPagedResultAsync(filter, ct);
    }

    public Task<int> CountUnreadAsync(Guid userId, IReadOnlyCollection<string> roles,
        CancellationToken ct = default) =>
        db.Notifications.AsNoTracking().Where(VisibleTo(userId, roles)).CountAsync(n => !n.IsRead, ct);

    /// <summary>Cập nhật hàng loạt ngay tại DB — không nạp entity lên bộ nhớ.</summary>
    public Task<int> MarkAllAsReadAsync(Guid userId, IReadOnlyCollection<string> roles,
        CancellationToken ct = default)
    {
        var mine = roles.ToArray();
        return db.Notifications
            .Where(n => !n.IsRead && (n.RecipientId == userId ||
                                      (n.RecipientId == null && n.TargetRole != null && mine.Contains(n.TargetRole))))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(n => n.IsRead, true)
                .SetProperty(n => n.ReadAtUtc, DateTime.UtcNow), ct);
    }

    /// <summary>Bản truy vấn của <see cref="NotificationMessage.IsVisibleTo"/>.</summary>
    private static Expression<Func<NotificationMessage, bool>> VisibleTo(Guid userId, IReadOnlyCollection<string> roles)
    {
        var mine = roles.ToArray();
        return n => n.RecipientId == userId ||
                    (n.RecipientId == null && (n.TargetRole == null || mine.Contains(n.TargetRole)));
    }

    public void Add(NotificationMessage notification) => db.Notifications.Add(notification);
    public void Remove(NotificationMessage notification) => db.Notifications.Remove(notification);
}
