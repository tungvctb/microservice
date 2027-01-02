using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Entities;
using Payment.Domain.Enums;

namespace Payment.Infrastructure.Persistence.Configurations;

public sealed class PaymentTransactionConfiguration : IEntityTypeConfiguration<PaymentTransaction>
{
    public void Configure(EntityTypeBuilder<PaymentTransaction> builder)
    {
        builder.ToTable("payments");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.OrderId).HasColumnName("order_id");
        builder.Property(x => x.OrderNumber).HasColumnName("order_number").HasMaxLength(40);
        builder.Property(x => x.CustomerId).HasColumnName("customer_id");
        builder.Property(x => x.Method).HasColumnName("method").HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(25);
        builder.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(100).IsRequired();
        builder.Property(x => x.TransactionRef).HasColumnName("transaction_ref").HasMaxLength(60);
        builder.Property(x => x.FailureReason).HasColumnName("failure_reason").HasMaxLength(500);
        builder.Property(x => x.RefundedAmount).HasColumnName("refunded_amount").HasPrecision(18, 2);
        builder.Property(x => x.CompletedAtUtc).HasColumnName("completed_at_utc");
        builder.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
        builder.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");

        builder.OwnsOne(x => x.Amount, money =>
        {
            money.Property(m => m.Amount).HasColumnName("amount").HasPrecision(18, 2).IsRequired();
            money.Property(m => m.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
        });
        builder.Navigation(x => x.Amount).IsRequired();

        builder.Property(x => x.Version).HasColumnName("xmin").HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();

        // Hai unique index này là tuyến phòng thủ cuối cùng chống trừ tiền 2 lần.
        builder.HasIndex(x => x.IdempotencyKey).IsUnique();
        builder.HasIndex(x => x.OrderId).IsUnique();
        builder.HasIndex(x => new { x.CustomerId, x.CreatedAtUtc });
        builder.HasIndex(x => x.Status);

        builder.HasMany(x => x.Refunds)
            .WithOne()
            .HasForeignKey(r => r.PaymentId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(x => x.Refunds).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Ignore(x => x.RefundableAmount);
        builder.Ignore(x => x.DomainEvents);
    }
}

public sealed class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.ToTable("refunds");
        builder.HasKey(x => x.Id);
        // Id do domain tự sinh — xem RefreshTokenConfiguration bên Identity: thiếu dòng này thì
        // refund mới thêm vào payment đã track sẽ bị sinh UPDATE thay vì INSERT.
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.PaymentId).HasColumnName("payment_id");
        builder.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(300).IsRequired();
        builder.Property(x => x.TransactionRef).HasColumnName("transaction_ref").HasMaxLength(60);
        builder.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
        builder.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");

        // Mặc định ở DB: dòng cũ nhận giá trị này, và bản cũ của service vẫn ghi được
        builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20)
            .HasDefaultValue(RefundStatus.Succeeded);
        builder.Property(x => x.Source).HasColumnName("source").HasConversion<string>().HasMaxLength(20)
            .HasDefaultValue(RefundSource.Manual);
        builder.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(100);
        builder.Property(x => x.FailureReason).HasColumnName("failure_reason").HasMaxLength(500);
        builder.Property(x => x.Note).HasColumnName("note").HasMaxLength(300);
        builder.Property(x => x.ApprovedBy).HasColumnName("approved_by");
        builder.Property(x => x.ApprovedByEmail).HasColumnName("approved_by_email").HasMaxLength(256);
        builder.Property(x => x.ApprovedAtUtc).HasColumnName("approved_at_utc");
        builder.Property(x => x.LastAttemptAtUtc).HasColumnName("last_attempt_at_utc");
        builder.Property(x => x.CompletedAtUtc).HasColumnName("completed_at_utc");

        builder.OwnsOne(x => x.Amount, money =>
        {
            money.Property(m => m.Amount).HasColumnName("amount").HasPrecision(18, 2).IsRequired();
            money.Property(m => m.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
        });
        builder.Navigation(x => x.Amount).IsRequired();

        builder.Ignore(x => x.HoldsMoney);
        builder.HasIndex(x => x.PaymentId);
        // Mỗi đơn hủy một khoản, kể cả khi việc hủy và việc thu cùng ghi
        builder.HasIndex(x => x.PaymentId, "ux_refunds_payment_order_cancelled")
            .IsUnique().HasFilter("source = 'OrderCancelled'");
    }
}

public sealed class CancelledOrderConfiguration : IEntityTypeConfiguration<CancelledOrder>
{
    public void Configure(EntityTypeBuilder<CancelledOrder> builder)
    {
        builder.ToTable("cancelled_orders");
        builder.HasKey(x => x.OrderId);
        builder.Property(x => x.OrderId).HasColumnName("order_id").ValueGeneratedNever();
        builder.Property(x => x.OrderNumber).HasColumnName("order_number")
            .HasMaxLength(CancelledOrder.OrderNumberMaxLength).IsRequired();
        builder.Property(x => x.CustomerId).HasColumnName("customer_id");
        builder.Property(x => x.Reason).HasColumnName("reason")
            .HasMaxLength(CancelledOrder.ReasonMaxLength).IsRequired();
        builder.Property(x => x.CancelledAtUtc).HasColumnName("cancelled_at_utc");
    }
}
