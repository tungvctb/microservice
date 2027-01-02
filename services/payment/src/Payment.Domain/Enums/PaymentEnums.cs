namespace Payment.Domain.Enums;

public enum PaymentStatus
{
    Pending = 0,
    Authorized = 1,   // đã giữ tiền, chưa trừ
    Captured = 2,     // đã trừ tiền
    Failed = 3,
    Refunded = 4,
    PartiallyRefunded = 5,
    Cancelled = 6     // đơn đã hủy mà chưa thu đồng nào, không thu được nữa
}

public enum PaymentMethod { CreditCard = 0, BankTransfer = 1, Cod = 2, Wallet = 3 }

// Giá trị 0 của RefundStatus và RefundSource trùng mặc định của cột trong DB, đừng đổi thứ tự.
public enum RefundStatus
{
    Succeeded = 0,      // đã hoàn
    Due = 1,            // cần hoàn, chờ duyệt
    Processing = 2,     // đang hoàn, hoặc chưa rõ kết quả
    Declined = 3,       // cổng từ chối
    NotCollected = 4    // đóng, chưa thu thật
}

public enum RefundSource
{
    Manual = 0,          // hoàn tay
    OrderCancelled = 1,  // sinh ra do đơn hủy, mỗi giao dịch tối đa một khoản
    ManualDue = 2        // hoàn tay bị cổng từ chối khi đơn đã hủy
}
