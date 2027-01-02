using BuildingBlocks.Application.Cqrs;
using BuildingBlocks.Application.Security;
using BuildingBlocks.Core.Abstractions;
using BuildingBlocks.Core.Results;
using FluentValidation;
using Payment.Application.Common;
using Payment.Domain.Enums;
using Payment.Domain.Errors;
using Payment.Domain.Repositories;

namespace Payment.Application.Payments.Commands;

/// <summary>Trừ tiền cho giao dịch đang ở trạng thái Authorized (điển hình: COD giao thành công).</summary>
public sealed record CapturePaymentCommand(Guid PaymentId) : ICommand<PaymentDto>;

internal sealed class CapturePaymentHandler(
    IPaymentRepository payments, IUnitOfWork unitOfWork,
    ICancelledOrderRepository cancelledOrders, CancelledOrderSettlement settlement, PaymentDtoFactory dtos)
    : ICommandHandler<CapturePaymentCommand, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(CapturePaymentCommand command, CancellationToken ct)
    {
        var payment = await payments.GetByIdAsync(command.PaymentId, ct);
        if (payment is null) return Result.Failure<PaymentDto>(PaymentErrors.NotFound(command.PaymentId));

        if (await cancelledOrders.FindAsync(payment.OrderId, ct) is not null)
        {
            await settlement.SettleAsync(payment.OrderId, ct);
            return Result.Failure<PaymentDto>(PaymentErrors.OrderCancelled);
        }

        payment.Capture(payment.TransactionRef ?? $"CAP-{Guid.NewGuid():N}"[..20]);
        await unitOfWork.SaveChangesAsync(CancellationToken.None);
        var settled = await settlement.SettleAsync(payment.OrderId, CancellationToken.None);

        return Result.Success(await dtos.CreateAsync(settled ?? payment, CancellationToken.None));
    }
}

/// <param name="ExpectedRefundedAmount">Số đã hoàn mà người bấm đang thấy; khác số hiện tại thì từ chối.</param>
public sealed record RefundPaymentCommand(Guid PaymentId, decimal Amount, string Reason,
    decimal? ExpectedRefundedAmount = null) : ICommand<PaymentDto>;

public sealed class RefundPaymentValidator : AbstractValidator<RefundPaymentCommand>
{
    public RefundPaymentValidator()
    {
        RuleFor(x => x.PaymentId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(300);
    }
}

internal sealed class RefundPaymentHandler(
    IPaymentRepository payments, IUnitOfWork unitOfWork, RefundExecution execution,
    ICurrentUser currentUser, IDateTimeProvider clock)
    : ICommandHandler<RefundPaymentCommand, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(RefundPaymentCommand command, CancellationToken ct)
    {
        var payment = await payments.GetByIdAsync(command.PaymentId, ct);
        if (payment is null) return Result.Failure<PaymentDto>(PaymentErrors.NotFound(command.PaymentId));

        // Xét ngay, trước trạng thái và số tiền: người bấm ở hộp cũ phải biết là dữ liệu đã đổi
        if (command.ExpectedRefundedAmount is { } expected && expected != payment.RefundedAmount)
            return Result.Failure<PaymentDto>(PaymentErrors.StaleData);

        if (payment.Refunds.Any(r => r.HoldsMoney))
            return Result.Failure<PaymentDto>(PaymentErrors.RefundInProgress);

        var refund = payment.BeginManualRefund(command.Amount, command.Reason,
            currentUser.UserId, currentUser.Email, clock.UtcNow);
        await unitOfWork.SaveChangesAsync(ct);   // giữ chỗ trước khi gọi cổng

        return await execution.ExecuteAsync(payment, refund);
    }
}

/// <summary>Duyệt một khoản cần hoàn, cũng dùng cho thử lại.</summary>
public sealed record ApproveRefundCommand(Guid PaymentId, Guid RefundId) : ICommand<PaymentDto>;

internal sealed class ApproveRefundHandler(
    IPaymentRepository payments, IUnitOfWork unitOfWork, RefundExecution execution,
    ICurrentUser currentUser, IDateTimeProvider clock)
    : ICommandHandler<ApproveRefundCommand, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(ApproveRefundCommand command, CancellationToken ct)
    {
        var payment = await payments.GetByIdAsync(command.PaymentId, ct);
        if (payment is null) return Result.Failure<PaymentDto>(PaymentErrors.NotFound(command.PaymentId));

        var refund = payment.Refunds.FirstOrDefault(r => r.Id == command.RefundId);
        if (refund is null) return Result.Failure<PaymentDto>(PaymentErrors.RefundNotFound);

        var now = clock.UtcNow;
        if (refund.IsClosed) return Result.Failure<PaymentDto>(PaymentErrors.RefundClosed);
        // Khoản "cần hoàn" của đơn COD không bao giờ gọi cổng
        if (refund.Status == RefundStatus.Due && payment.Method == PaymentMethod.Cod)
            return Result.Failure<PaymentDto>(PaymentErrors.RefundWrongMethod);
        if (refund.Status == RefundStatus.Processing && !refund.CanRetry(now))
            return Result.Failure<PaymentDto>(PaymentErrors.RefundProcessing);

        payment.StartRefundAttempt(refund, currentUser.UserId, currentUser.Email, now);
        await unitOfWork.SaveChangesAsync(ct);

        return await execution.ExecuteAsync(payment, refund);
    }
}

public enum CodCloseOutcome { ReturnedToCustomer, NotCollected }

/// <summary>Đóng khoản cần hoàn của đơn COD bằng tay, không gọi cổng.</summary>
public sealed record CloseCodRefundCommand(Guid PaymentId, Guid RefundId, CodCloseOutcome? Outcome, string? Note)
    : ICommand<PaymentDto>;

public sealed class CloseCodRefundValidator : AbstractValidator<CloseCodRefundCommand>
{
    // Hai câu về ghi chú kiểm trong handler: validator ghép tên trường vào đầu câu
    public CloseCodRefundValidator() => RuleFor(x => x.Outcome).NotNull().IsInEnum();
}

internal sealed class CloseCodRefundHandler(
    IPaymentRepository payments, IUnitOfWork unitOfWork, PaymentDtoFactory dtos,
    ICurrentUser currentUser, IDateTimeProvider clock)
    : ICommandHandler<CloseCodRefundCommand, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(CloseCodRefundCommand command, CancellationToken ct)
    {
        var note = command.Note?.Trim() ?? string.Empty;
        if (note.Length == 0) return Result.Failure<PaymentDto>(PaymentErrors.NoteRequired);
        if (note.Length > 300) return Result.Failure<PaymentDto>(PaymentErrors.NoteTooLong);

        var payment = await payments.GetByIdAsync(command.PaymentId, ct);
        if (payment is null) return Result.Failure<PaymentDto>(PaymentErrors.NotFound(command.PaymentId));

        var refund = payment.Refunds.FirstOrDefault(r => r.Id == command.RefundId);
        if (refund is null) return Result.Failure<PaymentDto>(PaymentErrors.RefundNotFound);
        if (payment.Method != PaymentMethod.Cod)
            return Result.Failure<PaymentDto>(PaymentErrors.RefundWrongMethod);
        if (refund.Status != RefundStatus.Due)
            return Result.Failure<PaymentDto>(refund.Status == RefundStatus.Processing
                ? PaymentErrors.RefundProcessing
                : PaymentErrors.RefundClosed);

        if (command.Outcome == CodCloseOutcome.ReturnedToCustomer)
        {
            payment.CloseRefundAsReturned(refund, note, currentUser.UserId, currentUser.Email, clock.UtcNow);
        }
        else
        {
            if (payment.RefundedAmount > 0)
                return Result.Failure<PaymentDto>(PaymentErrors.RefundAlreadyPartial);
            if (payment.Refunds.Any(r => r.Status == RefundStatus.Processing))
                return Result.Failure<PaymentDto>(PaymentErrors.RefundInProgress);

            payment.CloseAsNotCollected(note, currentUser.UserId, currentUser.Email, clock.UtcNow);
        }

        await unitOfWork.SaveChangesAsync(ct);
        return Result.Success(await dtos.CreateAsync(payment, CancellationToken.None));
    }
}

/// <summary>Đánh dấu thất bại thủ công — dùng khi vận hành cần can thiệp.</summary>
public sealed record FailPaymentCommand(Guid PaymentId, string Reason) : ICommand<PaymentDto>;

internal sealed class FailPaymentHandler(
    IPaymentRepository payments, IUnitOfWork unitOfWork, PaymentDtoFactory dtos)
    : ICommandHandler<FailPaymentCommand, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(FailPaymentCommand command, CancellationToken ct)
    {
        var payment = await payments.GetByIdAsync(command.PaymentId, ct);
        if (payment is null) return Result.Failure<PaymentDto>(PaymentErrors.NotFound(command.PaymentId));

        payment.Fail(command.Reason);
        await unitOfWork.SaveChangesAsync(ct);

        return Result.Success(await dtos.CreateAsync(payment, ct));
    }
}
