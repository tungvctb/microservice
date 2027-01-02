using BuildingBlocks.Core.Results;

namespace Payment.Domain.Errors;

public static class PaymentErrors
{
    public static Error NotFound(Guid id) =>
        Error.NotFound("payment.not_found", $"Không tìm thấy giao dịch {id}.");

    public static Error NotFoundForOrder(Guid orderId) =>
        Error.NotFound("payment.not_found_for_order", $"Đơn hàng {orderId} chưa có giao dịch thanh toán.");

    public static readonly Error Forbidden =
        Error.Forbidden("payment.forbidden", "Bạn không có quyền xem giao dịch này.");

    public static readonly Error OrderCancelled =
        Error.Conflict("payment.order_cancelled", "Đơn đã hủy nên không thu tiền được.");

    public static readonly Error RefundNotFound =
        Error.NotFound("payment.refund_not_found", "Không tìm thấy khoản hoàn này.");

    public static readonly Error RefundInProgress = Error.Conflict("payment.refund_in_progress",
        "Giao dịch này đang có khoản chờ duyệt hoặc đang hoàn.");

    public static readonly Error RefundProcessing = Error.Conflict("payment.refund_processing",
        "Khoản này đang được hoàn. Vui lòng chờ ít phút rồi tải lại trang.");

    public static readonly Error RefundClosed = Error.Conflict("payment.refund_closed",
        "Khoản hoàn này đã xử lý xong. Vui lòng tải lại trang.");

    public static readonly Error RefundWrongMethod = Error.Conflict("payment.refund_wrong_method",
        "Khoản này không xử lý theo cách đó được.");

    public static readonly Error RefundAlreadyPartial = Error.Conflict("payment.refund_already_partial",
        "Giao dịch đã hoàn một phần nên không chọn 'Chưa thu thật' được.");

    public static readonly Error RefundUnconfirmed = Error.Conflict("payment.refund_unconfirmed",
        "Chưa rõ kết quả, xem lại trạng thái trước khi bấm lần nữa.");

    /// <summary>Cùng mã và câu với lỗi ghi trùng lúc lưu, cho người bấm ở màn hình đã cũ.</summary>
    public static readonly Error StaleData = Error.Conflict("concurrency.conflict",
        "Dữ liệu vừa được người khác thay đổi. Vui lòng tải lại rồi thử lại.");

    public static readonly Error NoteRequired = Error.Validation("validation.failed", "Nhập ghi chú");
    public static readonly Error NoteTooLong = Error.Validation("validation.failed", "Tối đa 300 ký tự");

    public static Error GatewayDeclined(string reason) =>
        Error.Conflict("payment.gateway_declined", reason);
}
