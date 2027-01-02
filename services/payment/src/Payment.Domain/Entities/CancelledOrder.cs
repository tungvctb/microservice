namespace Payment.Domain.Entities;

/// <summary>Dấu đơn đã hủy. Lưu cả khi chưa có giao dịch, để không thu tiền về sau.</summary>
public sealed class CancelledOrder
{
    public const int OrderNumberMaxLength = 40;
    public const int ReasonMaxLength = 600;

    private CancelledOrder() { }

    public Guid OrderId { get; private set; }
    public string OrderNumber { get; private set; } = string.Empty;
    public Guid CustomerId { get; private set; }
    public string Reason { get; private set; } = string.Empty;
    public DateTime CancelledAtUtc { get; private set; }

    public static CancelledOrder Create(Guid orderId, string orderNumber, Guid customerId, string reason,
        DateTime cancelledAtUtc) => new()
    {
        OrderId = orderId,
        OrderNumber = Truncate(orderNumber, OrderNumberMaxLength),
        CustomerId = customerId,
        Reason = Truncate(reason, ReasonMaxLength),
        CancelledAtUtc = cancelledAtUtc
    };

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
