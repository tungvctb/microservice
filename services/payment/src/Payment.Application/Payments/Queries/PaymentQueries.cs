using BuildingBlocks.Application.Cqrs;
using BuildingBlocks.Application.Security;
using BuildingBlocks.Core.Pagination;
using BuildingBlocks.Core.Results;
using Payment.Application.Common;
using Payment.Domain.Enums;
using Payment.Domain.Errors;
using Payment.Domain.Repositories;

namespace Payment.Application.Payments.Queries;

public sealed record GetPaymentByIdQuery(Guid Id) : IQuery<PaymentDto>;

internal sealed class GetPaymentByIdHandler(
    IPaymentRepository payments, PaymentDtoFactory dtos, ICurrentUser currentUser)
    : IQueryHandler<GetPaymentByIdQuery, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(GetPaymentByIdQuery query, CancellationToken ct)
    {
        var staff = currentUser.IsStaff();
        if (!staff && currentUser.UserId is null) return Result.Failure<PaymentDto>(PaymentErrors.Forbidden);

        var payment = await payments.GetByIdAsync(query.Id, ct);
        // Người ngoài shop nhận cùng một câu dù giao dịch không có hay của người khác
        if (!staff && payment?.CustomerId != currentUser.UserId)
            return Result.Failure<PaymentDto>(PaymentErrors.Forbidden);

        return payment is null
            ? Result.Failure<PaymentDto>(PaymentErrors.NotFound(query.Id))
            : Result.Success(await dtos.CreateAsync(payment, ct));
    }
}

/// <param name="BySystem">
/// true khi service khác hỏi qua gRPC, không có người đăng nhập. Không bao giờ lấy từ request của người dùng.
/// </param>
public sealed record GetPaymentByOrderQuery(Guid OrderId, bool BySystem = false) : IQuery<PaymentDto>;

internal sealed class GetPaymentByOrderHandler(
    IPaymentRepository payments, PaymentDtoFactory dtos, ICurrentUser currentUser)
    : IQueryHandler<GetPaymentByOrderQuery, PaymentDto>
{
    public async Task<Result<PaymentDto>> Handle(GetPaymentByOrderQuery query, CancellationToken ct)
    {
        var all = query.BySystem || currentUser.IsStaff();
        if (!all && currentUser.UserId is null) return Result.Failure<PaymentDto>(PaymentErrors.Forbidden);

        var payment = await payments.GetByOrderIdAsync(query.OrderId, ct);
        // Đơn chưa có giao dịch cũng trả đúng câu đó, để không dò được đơn nào đã trả tiền
        if (!all && payment?.CustomerId != currentUser.UserId)
            return Result.Failure<PaymentDto>(PaymentErrors.Forbidden);

        return payment is null
            ? Result.Failure<PaymentDto>(PaymentErrors.NotFoundForOrder(query.OrderId))
            : Result.Success(await dtos.CreateAsync(payment, ct));
    }
}

public sealed record SearchPaymentsQuery(
    Guid? OrderId = null, Guid? CustomerId = null, PaymentStatus? Status = null,
    PaymentMethod? Method = null, DateTime? FromUtc = null, DateTime? ToUtc = null,
    int Page = 1, int PageSize = 20, bool NeedsRefund = false) : IQuery<PagedResult<PaymentDto>>;

internal sealed class SearchPaymentsHandler(
    IPaymentRepository payments, PaymentDtoFactory dtos, ICurrentUser currentUser)
    : IQueryHandler<SearchPaymentsQuery, PagedResult<PaymentDto>>
{
    public async Task<Result<PagedResult<PaymentDto>>> Handle(SearchPaymentsQuery query, CancellationToken ct)
    {
        var staff = currentUser.IsStaff();
        // Thiếu mã người dùng mà để bộ lọc trống thì sẽ ra mọi giao dịch
        if (!staff && currentUser.UserId is null)
            return Result.Failure<PagedResult<PaymentDto>>(PaymentErrors.Forbidden);

        var page = await payments.SearchAsync(new PaymentFilter
        {
            OrderId = query.OrderId,
            CustomerId = staff ? query.CustomerId : currentUser.UserId,
            Status = query.Status,
            Method = query.Method,
            FromUtc = query.FromUtc,
            ToUtc = query.ToUtc,
            NeedsRefund = query.NeedsRefund,
            Page = query.Page,
            PageSize = query.PageSize
        }, ct);

        return Result.Success(new PagedResult<PaymentDto>(
            await dtos.CreateManyAsync(page.Items.ToList(), ct), page.Page, page.PageSize, page.TotalCount));
    }
}
