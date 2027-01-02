using BuildingBlocks.Core.Domain;
using Payment.Domain.Enums;

namespace Payment.Domain.Entities;

/// <summary>Một khoản hoàn. Chỉ <see cref="PaymentTransaction"/> được thêm hay đổi, để dòng cha luôn đổi theo.</summary>
public sealed class Refund : Entity
{
    private Refund() { }

    public Guid PaymentId { get; private set; }
    public Money Amount { get; private set; } = Money.Zero();
    public string Reason { get; private set; } = string.Empty;
    /// <summary>Mã hoàn do cổng trả về; trống khi chưa có và với đơn COD.</summary>
    public string? TransactionRef { get; private set; }
    public RefundStatus Status { get; private set; }
    public RefundSource Source { get; private set; }
    /// <summary>Khóa gửi cổng. Chỉ đổi sau khi cổng từ chối rõ ràng.</summary>
    public string? IdempotencyKey { get; private set; }
    public string? FailureReason { get; private set; }
    public string? Note { get; private set; }
    public Guid? ApprovedBy { get; private set; }
    public string? ApprovedByEmail { get; private set; }
    public DateTime? ApprovedAtUtc { get; private set; }
    public DateTime? LastAttemptAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }

    /// <summary>Số tiền này đang bị giữ lại, không ai hoàn phần đó bằng đường khác.</summary>
    public bool HoldsMoney => Status is RefundStatus.Due or RefundStatus.Processing
                              || (Status == RefundStatus.Declined && Source != RefundSource.Manual);

    internal static Refund CreateDue(Guid paymentId, decimal amount, string currency, string reason,
        RefundSource source)
    {
        var refund = Create(paymentId, amount, currency, reason);
        refund.Status = RefundStatus.Due;
        refund.Source = source;
        refund.IdempotencyKey = NewKey();
        return refund;
    }

    private static string NewKey() => $"rf-{Guid.NewGuid():N}";

    internal static Refund Create(Guid paymentId, decimal amount, string currency, string reason) => new()
    {
        PaymentId = paymentId,
        Amount = Money.Of(amount, currency),
        Reason = reason
    };
}
