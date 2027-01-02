using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Payment.Domain.Enums;
using Payment.Infrastructure.Persistence;

namespace Payment.Tests;

/// <summary>Migration khoản cần hoàn chạy trên bảng đã có dữ liệu.</summary>
public sealed class MigrationTests
{
    private const string Before = "20260923043654_InitialPayment";

    private static PaymentDbContext Open(TestDatabase database) => new(new DbContextOptionsBuilder<PaymentDbContext>()
        .UseNpgsql(database.ConnectionString,
            npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "payment"))
        .Options);

    [Fact]
    public async Task Khoan_hoan_cu_thanh_Succeeded_Manual_va_ban_cu_van_ghi_duoc()
    {
        await using var database = await TestDatabase.CreateAsync("payment");
        await using var db = Open(database);
        await db.GetService<IMigrator>().MigrateAsync(Before);

        var paymentId = Guid.NewGuid();
        var at = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO payment.payments ("Id", order_id, customer_id, method, status, idempotency_key,
                transaction_ref, refunded_amount, created_at_utc, amount, currency)
            VALUES ({paymentId}, {Guid.NewGuid()}, {Guid.NewGuid()}, 'CreditCard', 'PartiallyRefunded', 'order-cu',
                'TXN-CU', 100000, {at}, 350000, 'VND')
            """);

        Task<int> InsertAsOldVersionAsync(Guid id) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO payment.refunds ("Id", payment_id, reason, transaction_ref, created_at_utc, amount, currency)
            VALUES ({id}, {paymentId}, 'Giao thiếu', 'RFD-CU', {at}, 50000, 'VND')
            """);

        var old = Guid.NewGuid();
        await InsertAsOldVersionAsync(old);

        await db.Database.MigrateAsync();

        // Bản cũ của service không biết cột mới: chạy song song lúc nâng cấp vẫn ghi được
        var written = Guid.NewGuid();
        await InsertAsOldVersionAsync(written);

        var payment = await db.Payments.AsNoTracking().Include(p => p.Refunds).SingleAsync();
        Assert.Null(payment.OrderNumber);
        Assert.Equal(PaymentStatus.PartiallyRefunded, payment.Status);
        Assert.Equal(new[] { old, written }.Order(), payment.Refunds.Select(r => r.Id).Order());
        Assert.All(payment.Refunds, r =>
        {
            Assert.Equal((RefundStatus.Succeeded, RefundSource.Manual), (r.Status, r.Source));
            Assert.Equal("RFD-CU", r.TransactionRef);
            Assert.Null(r.IdempotencyKey);
            Assert.False(r.HoldsMoney);
        });
        Assert.Empty(await db.CancelledOrders.ToListAsync());
    }

    [Fact]
    public async Task Model_khong_lech_migration()
    {
        await using var database = await TestDatabase.CreateAsync("payment");
        await using var db = Open(database);

        Assert.False(db.Database.HasPendingModelChanges());
    }
}
