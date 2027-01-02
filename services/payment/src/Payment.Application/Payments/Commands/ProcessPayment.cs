using BuildingBlocks.Application.Cqrs;
using BuildingBlocks.Core.Abstractions;
using BuildingBlocks.Core.Results;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Payment.Application.Common;
using Payment.Domain.Entities;
using Payment.Domain.Enums;
using Payment.Domain.Errors;
using Payment.Domain.Repositories;

namespace Payment.Application.Payments.Commands;

public sealed record ProcessPaymentCommand(
    Guid OrderId,
    Guid CustomerId,
    decimal Amount,
    string Currency,
    PaymentMethod Method,
    string IdempotencyKey) : ICommand<PaymentDto>
{
    /// <summary>Chỉ handler của event đặt hàng điền; body của API không nhận trường này.</summary>
    [JsonIgnore]
    public string? OrderNumber { get; init; }
}

public sealed class ProcessPaymentValidator : AbstractValidator<ProcessPaymentCommand>
{
    public ProcessPaymentValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.CustomerId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Currency).NotEmpty().Length(3);
        RuleFor(x => x.IdempotencyKey).NotEmpty().MaximumLength(100);
    }
}

/// <summary>
/// Bước 2 của saga. Idempotent hai lớp: theo IdempotencyKey và theo OrderId —
/// gọi lại bao nhiêu lần cũng chỉ có đúng 1 giao dịch cho mỗi đơn.
/// </summary>
internal sealed class ProcessPaymentHandler(
    IPaymentRepository payments,
    IPaymentGateway gateway,
    IUnitOfWork unitOfWork,
    ICancelledOrderRepository cancelledOrders,
    CancelledOrderSettlement settlement,
    PaymentDtoFactory dtos,
    ILogger<ProcessPaymentHandler> logger) : ICommandHandler<ProcessPaymentCommand, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(ProcessPaymentCommand command, CancellationToken ct)
    {
        // Xét dấu hủy trước tiên, trước cả chỗ trả về giao dịch có sẵn
        if (await cancelledOrders.FindAsync(command.OrderId, ct) is not null)
        {
            await settlement.SettleAsync(command.OrderId, ct);
            return Result.Failure<PaymentDto>(PaymentErrors.OrderCancelled);
        }

        var existing = await payments.GetByIdempotencyKeyAsync(command.IdempotencyKey, ct)
                       ?? await payments.GetByOrderIdAsync(command.OrderId, ct);

        if (existing is not null)
        {
            logger.LogInformation("Bỏ qua xử lý trùng cho đơn {OrderId} — đã có giao dịch {PaymentId} ({Status})",
                command.OrderId, existing.Id, existing.Status);
            // Đọc lại dấu hủy: lần trước có thể đã thu rồi dừng trước khi kịp ghi khoản cần hoàn
            var current = await settlement.SettleAsync(existing.OrderId, ct) ?? existing;
            return Result.Success(await dtos.CreateAsync(current, ct));
        }

        var payment = PaymentTransaction.Create(command.OrderId, command.CustomerId,
            command.Amount, command.Currency, command.Method, command.IdempotencyKey, command.OrderNumber);

        payments.Add(payment);

        // COD chưa thu tiền lúc đặt hàng — chỉ ghi nhận, capture khi giao xong.
        if (command.Method == PaymentMethod.Cod)
        {
            payment.Authorize($"COD-{payment.Id:N}"[..20]);
            return await SaveAndSettleAsync(payment);
        }

        var gatewayResult = await gateway.ChargeAsync(new GatewayChargeRequest(
            command.OrderId, command.CustomerId, command.Amount, command.Currency,
            command.Method.ToString(), command.IdempotencyKey), CancellationToken.None);

        if (gatewayResult.Success)
            payment.Capture(gatewayResult.TransactionRef!);
        else
            payment.Fail(gatewayResult.FailureReason ?? "Cổng thanh toán từ chối giao dịch.");

        logger.LogInformation("Thanh toán đơn {OrderId}: {Status}", command.OrderId, payment.Status);
        return await SaveAndSettleAsync(payment);
    }

    // Từ lúc gọi cổng trở đi không dùng token của request: người gọi ngắt thì giao dịch vẫn phải được lưu.
    // Lưu xong mới đọc lại dấu hủy, vì đơn có thể vừa bị hủy.
    private async Task<Result<PaymentDto>> SaveAndSettleAsync(PaymentTransaction payment)
    {
        await unitOfWork.SaveChangesAsync(CancellationToken.None);
        var settled = await settlement.SettleAsync(payment.OrderId, CancellationToken.None);
        return Result.Success(await dtos.CreateAsync(settled ?? payment, CancellationToken.None));
    }
}
