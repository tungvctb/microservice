using BuildingBlocks.Core.Domain;
using BuildingBlocks.Core.Exceptions;
using Payment.Domain.Enums;
using Payment.Domain.Events;

namespace Payment.Domain.Entities;

/// <summary>
/// Giao dịch thanh toán của 1 đơn hàng. IdempotencyKey đảm bảo retry mạng
/// không tạo ra 2 lần trừ tiền — bài toán kinh điển của thanh toán phân tán.
/// </summary>
public sealed class PaymentTransaction : AggregateRoot
{
    private readonly List<Refund> _refunds = new();

    private PaymentTransaction() { }

    public Guid OrderId { get; private set; }
    public Guid CustomerId { get; private set; }
    public Money Amount { get; private set; } = Money.Zero();
    public PaymentMethod Method { get; private set; }
    public PaymentStatus Status { get; private set; } = PaymentStatus.Pending;
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string? TransactionRef { get; private set; }
    public string? FailureReason { get; private set; }
    public decimal RefundedAmount { get; private set; }
    /// <summary>Mã đơn cho người đọc; chỉ có ở giao dịch tạo từ event đặt hàng.</summary>
    public string? OrderNumber { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }

    public IReadOnlyCollection<Refund> Refunds => _refunds.AsReadOnly();
    /// <summary>Tiền của các khoản chưa xử lý xong.</summary>
    public decimal HeldAmount => _refunds.Where(r => r.HoldsMoney).Sum(r => r.Amount.Amount);

    /// <summary>Còn được hoàn: đã thu trừ đã hoàn trừ đang bị giữ.</summary>
    public decimal RefundableAmount => Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded
        ? Amount.Amount - RefundedAmount - HeldAmount
        : 0;

    public static PaymentTransaction Create(Guid orderId, Guid customerId, decimal amount,
        string currency, PaymentMethod method, string idempotencyKey, string? orderNumber = null)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new DomainException("payment.missing_idempotency_key", "Thiếu idempotency key.");

        return new PaymentTransaction
        {
            OrderId = orderId,
            CustomerId = customerId,
            Amount = Money.Of(amount, currency),
            Method = method,
            IdempotencyKey = idempotencyKey,
            OrderNumber = orderNumber
        };
    }

    public void Authorize(string transactionRef)
    {
        EnsureStatus(PaymentStatus.Pending);
        Status = PaymentStatus.Authorized;
        TransactionRef = transactionRef;
        Touch();
    }

    /// <summary>Trừ tiền thật. COD đi thẳng từ Pending sang Captured khi giao hàng xong.</summary>
    public void Capture(string transactionRef)
    {
        if (Status is not (PaymentStatus.Pending or PaymentStatus.Authorized))
            throw new DomainException("payment.invalid_state",
                $"Không thể capture khi đang ở trạng thái {Status}.");

        Status = PaymentStatus.Captured;
        TransactionRef = transactionRef;
        CompletedAtUtc = DateTime.UtcNow;
        FailureReason = null;
        Touch();

        Raise(new PaymentSucceededDomainEvent(Id, OrderId, CustomerId,
            Amount.Amount, Amount.Currency, transactionRef));
    }

    public void Fail(string reason)
    {
        if (Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded
            or PaymentStatus.Cancelled)
            throw new DomainException("payment.invalid_state",
                $"Giao dịch đã {Status}, không thể đánh dấu thất bại.");

        Status = PaymentStatus.Failed;
        FailureReason = reason;
        CompletedAtUtc = DateTime.UtcNow;
        Touch();

        Raise(new PaymentFailedDomainEvent(Id, OrderId, CustomerId, Amount.Amount, reason));
    }

    /// <summary>
    /// Xử lý giao dịch của một đơn đã hủy. Gọi bao nhiêu lần cũng chỉ ra một khoản cần hoàn.
    /// </summary>
    public void ApplyOrderCancelled(string orderNumber)
    {
        if (Status is PaymentStatus.Pending or PaymentStatus.Authorized)
        {
            // Chưa thu đồng nào: đóng lại, không phải thanh toán thất bại
            Status = PaymentStatus.Cancelled;
            CompletedAtUtc = DateTime.UtcNow;
            Touch();
        }
        else if (RefundableAmount > 0 && _refunds.All(r => r.Source != RefundSource.OrderCancelled))
        {
            var refund = Refund.CreateDue(Id, RefundableAmount, Amount.Currency, "Đơn đã hủy",
                RefundSource.OrderCancelled);
            _refunds.Add(refund);
            Touch();
            Raise(new PaymentRefundDueDomainEvent(refund.Id, Id, OrderId, orderNumber,
                refund.Amount.Amount, refund.Amount.Currency));
        }

        // Còn lệnh hoàn đang chạy thì dòng này phải đổi, kể cả khi không thêm khoản nào: lệnh đó đã đọc
        // "đơn chưa hủy", phải gặp ghi trùng để đọc lại. Không thì cổng từ chối là mất khoản cần hoàn.
        if (_refunds.Any(r => r.Status == RefundStatus.Processing)) Touch();
    }

    /// <summary>Mở một lệnh hoàn tay: giữ chỗ số tiền, chưa cộng vào số đã hoàn cho tới khi cổng trả lời.</summary>
    public Refund BeginManualRefund(decimal amount, string reason, Guid? userId, string? email, DateTime now)
    {
        if (Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded))
            throw new DomainException("payment.not_refundable",
                "Chỉ hoàn tiền được giao dịch đã trừ tiền thành công.");

        amount = Money.Of(Math.Max(amount, 0), Amount.Currency).Amount;   // xét trên số sẽ thật sự lưu
        if (amount <= 0 || amount > RefundableAmount)
            throw new DomainException("payment.invalid_refund_amount",
                $"Số tiền hoàn phải trong khoảng (0, {RefundableAmount}].");

        var refund = Refund.CreateManual(Id, amount, Amount.Currency, reason);
        _refunds.Add(refund);
        refund.StartAttempt(userId, email, now);
        Touch();
        return refund;
    }

    /// <summary>Duyệt hoặc thử lại một khoản: sang đang hoàn, xóa lý do của lần trước.</summary>
    public void StartRefundAttempt(Refund refund, Guid? userId, string? email, DateTime now)
    {
        refund.StartAttempt(userId, email, now);
        Touch();
    }

    /// <summary>Tiền đã ra (cổng trả lời đồng ý, hoặc đã trả tay cho khách COD).</summary>
    public void CompleteRefund(Refund refund, string? gatewayRef, DateTime now)
    {
        refund.Succeed(gatewayRef, now);
        RefundedAmount += refund.Amount.Amount;
        Status = RefundedAmount >= Amount.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        Touch();

        // Thông báo đi theo chủ giao dịch, không theo khách ghi trên dấu đơn hủy
        Raise(new PaymentRefundedDomainEvent(Id, OrderId, CustomerId, refund.Id, refund.Amount.Amount,
            refund.Amount.Currency, refund.Reason));
    }

    /// <summary>Cổng từ chối rõ ràng.</summary>
    /// <param name="cancelledOrderNumber">Mã đơn nếu đơn đã hủy, null nếu chưa.</param>
    public void DeclineRefund(Refund refund, string reason, string? cancelledOrderNumber)
    {
        // Lệnh hoàn tay của đơn đã hủy: tiền vẫn phải có một khoản để duyệt
        if (refund.Source == RefundSource.Manual && cancelledOrderNumber is not null)
        {
            refund.BecomeDue(reason);
            Raise(new PaymentRefundDueDomainEvent(refund.Id, Id, OrderId, cancelledOrderNumber,
                refund.Amount.Amount, refund.Amount.Currency));
        }
        else
        {
            refund.Decline(reason);
        }

        Touch();
    }

    public void MarkRefundUnconfirmed(Refund refund)
    {
        refund.MarkUnconfirmed();
        Touch();
    }

    /// <summary>COD "Đã trả khách": chỉ đóng đúng khoản được chọn.</summary>
    public void CloseRefundAsReturned(Refund refund, string note, Guid? userId, string? email, DateTime now)
    {
        refund.RecordDecision(note, userId, email, now);
        CompleteRefund(refund, null, now);
    }

    /// <summary>COD "Chưa thu thật": đóng mọi khoản đang chờ, giao dịch coi như chưa thu đồng nào.</summary>
    public void CloseAsNotCollected(string note, Guid? userId, string? email, DateTime now)
    {
        foreach (var refund in _refunds.Where(r => r.Status == RefundStatus.Due))
        {
            refund.RecordDecision(note, userId, email, now);
            refund.CloseAsNotCollected(now);
        }

        Status = PaymentStatus.Cancelled;
        Touch();
    }

    private void EnsureStatus(PaymentStatus expected)
    {
        if (Status != expected)
            throw new DomainException("payment.invalid_state",
                $"Giao dịch đang ở {Status}, cần {expected}.");
    }
}
