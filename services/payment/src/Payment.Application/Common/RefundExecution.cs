using BuildingBlocks.Core.Abstractions;
using BuildingBlocks.Core.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Payment.Domain.Entities;
using Payment.Domain.Enums;
using Payment.Domain.Errors;
using Payment.Domain.Repositories;

namespace Payment.Application.Common;

public sealed class RefundOptions
{
    public TimeSpan GatewayTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Gọi cổng cho một khoản đã lưu "đang hoàn" rồi lưu kết quả. Không nhận token của request: từ đây trở đi
/// người bấm đóng trang thì kết quả vẫn phải được lưu.
/// </summary>
public sealed class RefundExecution(
    IPaymentGateway gateway, FreshScope fresh, PaymentDtoFactory dtos, IDateTimeProvider clock,
    RefundOptions options, ILogger<RefundExecution> logger)
{
    public async Task<Result<PaymentDto>> ExecuteAsync(PaymentTransaction payment, Refund refund)
    {
        var key = refund.IdempotencyKey!;
        var answer = await CallGatewayAsync(payment.TransactionRef!, refund.Amount.Amount, key);

        PaymentTransaction saved;
        try
        {
            saved = await fresh.RunAsync(async services =>
            {
                // Đọc giao dịch TRƯỚC, dấu hủy SAU: đọc ngược lại mà việc hủy chen vào giữa thì cầm phiên bản mới
                // của dòng, lưu "bị từ chối" không gặp ghi trùng và mất khoản cần hoàn
                var current = (await services.GetRequiredService<IPaymentRepository>()
                    .GetByIdAsync(payment.Id, CancellationToken.None))!;
                var target = current.Refunds.Single(r => r.Id == refund.Id);

                // Lần gọi khác đã ghi kết quả, hoặc khóa đã đổi: không cộng tiền hai lần
                if (target.Status != RefundStatus.Processing || target.IdempotencyKey != key) return current;

                if (answer is null)
                {
                    current.MarkRefundUnconfirmed(target);
                }
                else if (answer.Success)
                {
                    current.CompleteRefund(target, answer.TransactionRef, clock.UtcNow);
                }
                else
                {
                    var marker = await services.GetRequiredService<ICancelledOrderRepository>()
                        .FindAsync(current.OrderId, CancellationToken.None);
                    current.DeclineRefund(target, answer.FailureReason ?? DefaultDeclineReason, marker?.OrderNumber);
                }

                await services.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
                return current;
            });
        }
        catch (Exception ex)
        {
            // Cổng đã được gọi mà không lưu được kết quả: khoản còn "đang hoàn", thử lại sau 5 phút bằng khóa cũ
            logger.LogError(ex, "Không lưu được kết quả hoàn tiền của khoản {RefundId}, khóa {Key}", refund.Id, key);
            return Result.Failure<PaymentDto>(PaymentErrors.RefundUnconfirmed);
        }

        // Trả lời theo trạng thái đã lưu, không theo câu trả lời của lần gọi này: khoản có thể đã có kết quả
        // từ trước (lưu xong mà mất phản hồi, hoặc lần gọi khác ghi trước)
        var outcome = saved.Refunds.Single(r => r.Id == refund.Id);
        return outcome.Status switch
        {
            RefundStatus.Succeeded => Result.Success(await dtos.CreateAsync(saved, CancellationToken.None)),
            // "Due" ở đây là lệnh hoàn tay bị từ chối khi đơn đã hủy
            RefundStatus.Declined or RefundStatus.Due => Result.Failure<PaymentDto>(
                PaymentErrors.GatewayDeclined(outcome.FailureReason ?? DefaultDeclineReason)),
            _ => Result.Failure<PaymentDto>(PaymentErrors.RefundUnconfirmed)
        };
    }

    private const string DefaultDeclineReason = "Hoàn tiền thất bại.";

    /// <returns>null khi không rõ cổng đã hoàn hay chưa.</returns>
    private async Task<GatewayResult?> CallGatewayAsync(string transactionRef, decimal amount, string key)
    {
        using var timeout = new CancellationTokenSource(options.GatewayTimeout);
        try
        {
            // WaitAsync: cổng không nghe token thì vẫn thôi chờ đúng hạn
            return await gateway.RefundAsync(transactionRef, amount, key, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Không rõ kết quả hoàn tiền của giao dịch {Ref}, khóa {Key}", transactionRef, key);
            return null;
        }
    }
}
