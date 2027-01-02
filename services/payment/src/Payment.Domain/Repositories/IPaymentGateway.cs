namespace Payment.Domain.Repositories;

/// <summary>
/// Trừu tượng cổng thanh toán. Bản demo dùng gateway giả lập;
/// đổi sang VNPay/Stripe chỉ cần thay implementation, không đụng tới domain.
/// </summary>
public interface IPaymentGateway
{
    Task<GatewayResult> ChargeAsync(GatewayChargeRequest request, CancellationToken ct = default);
    /// <param name="idempotencyKey">Gọi lại cùng khóa thì cổng không trả tiền lần nữa, trả đúng kết quả cũ.</param>
    /// <returns>
    /// <see cref="GatewayResult.Success"/> là false nghĩa là cổng CHẮC CHẮN không trả tiền: sau đó khóa được đổi,
    /// lần thử lại là một lệnh mới. Đang xử lý, hết giờ hay không rõ kết quả thì phải ném lỗi.
    /// </returns>
    Task<GatewayResult> RefundAsync(string transactionRef, decimal amount, string idempotencyKey,
        CancellationToken ct = default);
}

public sealed record GatewayChargeRequest(
    Guid OrderId, Guid CustomerId, decimal Amount, string Currency, string Method, string IdempotencyKey);

public sealed record GatewayResult(bool Success, string? TransactionRef, string? FailureReason);
