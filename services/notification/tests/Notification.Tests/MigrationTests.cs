using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Notification.Infrastructure.Persistence;

namespace Notification.Tests;

/// <summary>Migration thêm vai trò nhận chạy trên bảng đã có dữ liệu.</summary>
public sealed class MigrationTests
{
    private const string Before = "20260923044703_InitialNotification";

    [Fact]
    public async Task Chi_canh_bao_ton_kho_cu_duoc_gan_vai_Manager()
    {
        await using var database = await TestDatabase.CreateAsync("notification");
        await using var db = new NotificationDbContext(new DbContextOptionsBuilder<NotificationDbContext>()
            .UseNpgsql(database.ConnectionString,
                npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "notification"))
            .Options);

        await db.GetService<IMigrator>().MigrateAsync(Before);

        const string lowStock = """{"event":"inventory.low_stock","sku":"AO-01"}""";
        var recipient = Guid.NewGuid();
        var rows = new (string Title, Guid? Recipient, string Metadata, bool IsRead, string? Role)[]
        {
            ("canh-bao-chua-doc", null, lowStock, false, "Manager"),
            ("canh-bao-da-doc", null, lowStock, true, "Manager"),
            ("chung", null, "{}", false, null),
            ("gui-tay-cho-Manager", null, "{}", false, null),
            ("su-kien-khac", null, """{"event":"order.placed"}""", false, null),
            ("rieng", recipient, "{}", false, null),
            ("rieng-co-cung-su-kien", recipient, lowStock, false, null)
        };
        var sentAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        foreach (var row in rows)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO notification.notifications
                    ("Id", recipient_id, title, body, severity, channel, metadata, is_read, created_at_utc)
                VALUES ({Guid.NewGuid()}, {row.Recipient}, {row.Title}, 'Nội dung', 'Info', 'InApp',
                        {row.Metadata}::jsonb, {row.IsRead}, {sentAt})
                """);

        await db.Database.MigrateAsync();

        var after = await db.Notifications.AsNoTracking().ToDictionaryAsync(n => n.Title);
        Assert.Equal(rows.Length, after.Count);
        foreach (var row in rows)
        {
            var saved = after[row.Title];
            Assert.Equal(row.Role, saved.TargetRole);
            Assert.Equal(row.Recipient, saved.RecipientId);
            Assert.Equal("Nội dung", saved.Body);
            Assert.Equal(row.IsRead, saved.IsRead);
            Assert.Equal(sentAt, saved.CreatedAtUtc);
        }

        // Đúng ba loại dòng cũ: khách chỉ còn thấy thông báo chung, Manager thấy cả cảnh báo
        var repository = new Notification.Infrastructure.Persistence.Repositories.NotificationRepository(db);
        Assert.Equal(3, await repository.CountUnreadAsync(Guid.NewGuid(), new[] { "Customer" }));
        Assert.Equal(4, await repository.CountUnreadAsync(Guid.NewGuid(), new[] { "Manager" }));
        // Người chỉ có vai Admin không bị đếm, cũng không thấy cảnh báo tồn kho cũ
        var admin = Guid.NewGuid();
        Assert.Equal(3, await repository.CountUnreadAsync(admin, new[] { "Admin" }));
        var seen = await repository.SearchAsync(
            new Notification.Domain.Repositories.NotificationFilter
            {
                RecipientId = admin, Roles = new[] { "Admin" }, PageSize = 50
            });
        Assert.DoesNotContain(seen.Items, n => n.Title.StartsWith("canh-bao"));
    }

    [Fact]
    public async Task Model_khong_lech_migration()
    {
        await using var database = await TestDatabase.CreateAsync("notification");
        await using var db = new NotificationDbContext(new DbContextOptionsBuilder<NotificationDbContext>()
            .UseNpgsql(database.ConnectionString).Options);

        Assert.False(db.Database.HasPendingModelChanges());
    }
}
