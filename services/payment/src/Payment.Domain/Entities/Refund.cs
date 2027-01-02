using BuildingBlocks.Core.Domain;
using Payment.Domain.Enums;

namespace Payment.Domain.Entities;

/// <summary>Một khoản hoàn. Chỉ <see cref="PaymentTransaction"/> được thêm hay đổi, để dòng cha luôn đổi theo.</summary>
public sealed class Refund : Entity
{
    public const string NoAnswerReason = "Không nhận được trả lời từ cổng thanh toán.";
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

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

    /// <summary>Đã xong, không duyệt hay đóng được nữa.</summary>
    public bool IsClosed => Status is RefundStatus.Succeeded or RefundStatus.NotCollected
                            || (Status == RefundStatus.Declined && Source == RefundSource.Manual);

    /// <summary>
    /// Khoản đang hoàn được thử lại khi lần trước chưa rõ kết quả, hoặc lần thử gần nhất đã quá 5 phút.
    /// </summary>
    public bool CanRetry(DateTime now) => Status == RefundStatus.Processing
        && (FailureReason is not null || LastAttemptAtUtc is null || now - LastAttemptAtUtc > RetryAfter);

    internal static Refund CreateDue(Guid paymentId, decimal amount, string currency, string reason,
        RefundSource source) => new()
    {
        PaymentId = paymentId,
        Amount = Money.Of(amount, currency),
        Reason = reason,
        Status = RefundStatus.Due,
        Source = source,
        IdempotencyKey = NewKey()
    };

    internal static Refund CreateManual(Guid paymentId, decimal amount, string currency, string reason) => new()
    {
        PaymentId = paymentId,
        Amount = Money.Of(amount, currency),
        Reason = reason,
        Source = RefundSource.Manual,
        IdempotencyKey = NewKey()
    };

    internal void StartAttempt(Guid? userId, string? email, DateTime now)
    {
        Status = RefundStatus.Processing;
        FailureReason = null;
        ApprovedBy = userId;
        ApprovedByEmail = email;
        ApprovedAtUtc = now;
        LastAttemptAtUtc = now;
        Touch();
    }

    internal void Succeed(string? gatewayRef, DateTime now)
    {
        Status = RefundStatus.Succeeded;
        TransactionRef = gatewayRef;
        FailureReason = null;
        CompletedAtUtc = now;
        Touch();
    }

    internal void Decline(string reason)
    {
        Status = RefundStatus.Declined;
        FailureReason = Truncate(reason);
        IdempotencyKey = NewKey();
        Touch();
    }

    internal void BecomeDue(string reason)
    {
        Decline(reason);
        Status = RefundStatus.Due;
        Source = RefundSource.ManualDue;
    }

    internal void MarkUnconfirmed()
    {
        FailureReason = NoAnswerReason;
        Touch();
    }

    internal void RecordDecision(string note, Guid? userId, string? email, DateTime now)
    {
        Note = note;
        ApprovedBy = userId;
        ApprovedByEmail = email;
        ApprovedAtUtc = now;
        Touch();
    }

    internal void CloseAsNotCollected(DateTime now)
    {
        Status = RefundStatus.NotCollected;
        CompletedAtUtc = now;
        Touch();
    }

    private static string NewKey() => $"rf-{Guid.NewGuid():N}";

    private static string Truncate(string value) => value.Length <= 500 ? value : value[..500];
}
