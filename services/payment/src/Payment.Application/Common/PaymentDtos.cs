using BuildingBlocks.Application.Security;
using BuildingBlocks.Core.Abstractions;
using Payment.Domain.Entities;
using Payment.Domain.Enums;
using Payment.Domain.Repositories;

namespace Payment.Application.Common;

public sealed record PaymentDto(
    Guid Id, Guid OrderId, Guid CustomerId, decimal Amount, string Currency,
    PaymentMethod Method, PaymentStatus Status, string? TransactionRef,
    string? FailureReason, decimal RefundedAmount, decimal RefundableAmount,
    DateTime CreatedAtUtc, DateTime? CompletedAtUtc, IReadOnlyList<RefundDto> Refunds,
    string? OrderNumber, bool CanRefund);

public sealed record RefundDto(Guid Id, decimal Amount, string Currency, string Reason,
    string? TransactionRef, DateTime CreatedAtUtc, RefundStatus Status, RefundSource Source,
    string? FailureReason, string? Note, DateTime? ApprovedAtUtc, DateTime? CompletedAtUtc,
    bool CanApprove, bool CanCloseCod);

/// <summary>
/// Dựng DTO theo người đang gọi: mã đơn, ghi chú, lý do lỗi và hai nút chỉ dành cho Admin, Manager.
/// Không bao giờ trả người duyệt.
/// </summary>
public sealed class PaymentDtoFactory(
    ICurrentUser currentUser, IDateTimeProvider clock, ICancelledOrderRepository cancelledOrders)
{
    public async Task<PaymentDto> CreateAsync(PaymentTransaction payment, CancellationToken ct) =>
        (await CreateManyAsync(new[] { payment }, ct))[0];

    public async Task<IReadOnlyList<PaymentDto>> CreateManyAsync(IReadOnlyList<PaymentTransaction> payments,
        CancellationToken ct)
    {
        var staff = currentUser.Roles.Any(r => r is "Admin" or "Manager");

        // Giao dịch không có mã đơn (tạo tay, hoặc từ bản cũ) thì lấy ở dấu đơn hủy
        var missing = staff
            ? payments.Where(p => p.OrderNumber is null).Select(p => p.OrderId).ToList()
            : new List<Guid>();
        var numbers = missing.Count == 0
            ? new Dictionary<Guid, string>()
            : await cancelledOrders.GetOrderNumbersAsync(missing, ct);

        var now = clock.UtcNow;
        return payments.Select(p => ToDto(p, staff,
            staff ? p.OrderNumber ?? numbers.GetValueOrDefault(p.OrderId) : null, now)).ToList();
    }

    private static PaymentDto ToDto(PaymentTransaction p, bool staff, string? orderNumber, DateTime now) => new(
        p.Id, p.OrderId, p.CustomerId, p.Amount.Amount, p.Amount.Currency, p.Method, p.Status,
        p.TransactionRef, p.FailureReason, p.RefundedAmount, p.RefundableAmount,
        p.CreatedAtUtc, p.CompletedAtUtc,
        p.Refunds.OrderBy(r => r.CreatedAtUtc).ThenBy(r => r.Id).Select(r => ToDto(p, r, staff, now)).ToList(),
        orderNumber,
        p.RefundableAmount > 0 && p.HeldAmount == 0);

    private static RefundDto ToDto(PaymentTransaction p, Refund r, bool staff, DateTime now)
    {
        var cod = p.Method == PaymentMethod.Cod;
        var canApprove = r.Status == RefundStatus.Processing
            ? r.CanRetry(now)
            : !cod && r.HoldsMoney;

        return new RefundDto(r.Id, r.Amount.Amount, r.Amount.Currency, r.Reason, r.TransactionRef, r.CreatedAtUtc,
            r.Status, r.Source,
            staff ? r.FailureReason : null,
            staff ? r.Note : null,
            r.ApprovedAtUtc, r.CompletedAtUtc,
            staff && canApprove,
            staff && cod && r.Status == RefundStatus.Due);
    }
}
