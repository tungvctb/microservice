using BuildingBlocks.Application.Messaging;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Common;
using Payment.Domain.Entities;
using Payment.Domain.Repositories;

namespace Payment.Application.EventHandlers;

/// <summary>Đơn hủy: lưu dấu hủy trước, lưu xong mới đọc giao dịch và xử lý.</summary>
public sealed class OrderCancelledHandler(FreshScope fresh, CancelledOrderSettlement settlement)
    : IIntegrationEventHandler<OrderCancelledIntegrationEvent>
{
    public async Task HandleAsync(OrderCancelledIntegrationEvent @event, CancellationToken ct)
    {
        await fresh.RunAsync(async services =>
        {
            var cancelledOrders = services.GetRequiredService<ICancelledOrderRepository>();
            if (await cancelledOrders.FindAsync(@event.OrderId, ct) is not null) return false;

            cancelledOrders.Add(CancelledOrder.Create(@event.OrderId, @event.OrderNumber, @event.CustomerId,
                @event.Reason, @event.OccurredOnUtc));
            await services.GetRequiredService<IUnitOfWork>().SaveChangesAsync(ct);
            return true;
        });

        await settlement.SettleAsync(@event.OrderId, ct);
    }
}
