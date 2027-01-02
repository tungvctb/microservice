using BuildingBlocks.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Payment.Domain.Entities;
using Payment.Domain.Repositories;

namespace Payment.Application.Common;

/// <summary>
/// Đối chiếu dấu đơn đã hủy với giao dịch của đơn. Bên hủy và bên thu đều lưu phần của mình trước rồi
/// mới gọi vào đây, nên bên nào xong sau cũng thấy bên kia.
/// </summary>
public sealed class CancelledOrderSettlement(FreshScope fresh)
{
    /// <returns>Giao dịch sau khi xử lý; null khi đơn không có dấu hủy hoặc chưa có giao dịch.</returns>
    public Task<PaymentTransaction?> SettleAsync(Guid orderId, CancellationToken ct) =>
        fresh.RunAsync<PaymentTransaction?>(async services =>
        {
            var marker = await services.GetRequiredService<ICancelledOrderRepository>().FindAsync(orderId, ct);
            if (marker is null) return null;

            var payment = await services.GetRequiredService<IPaymentRepository>().GetByOrderIdAsync(orderId, ct);
            if (payment is null) return null;

            payment.ApplyOrderCancelled(marker.OrderNumber);
            await services.GetRequiredService<IUnitOfWork>().SaveChangesAsync(ct);
            return payment;
        });
}
