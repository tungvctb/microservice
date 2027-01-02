using BuildingBlocks.Application.Caching;
using BuildingBlocks.Application.Cqrs;
using BuildingBlocks.Core.Abstractions;
using BuildingBlocks.Core.Results;
using Inventory.Application.Common;
using Inventory.Domain.Entities;
using Inventory.Domain.Enums;
using Inventory.Domain.Errors;
using Inventory.Domain.Repositories;
using Microsoft.Extensions.Logging;

namespace Inventory.Application.Reservations.Commands;

/// <summary>
/// Đơn bị hủy hẳn. Khác <see cref="ReleaseReservationCommand"/> ở chỗ giữ chỗ đã chốt thì hàng về lại kho,
/// nên chỉ được gọi từ event đơn bị hủy.
/// </summary>
public sealed record CancelOrderStockCommand(Guid OrderId, string OrderNumber, string? Reason = null) : ICommand<Unit>;

internal sealed class CancelOrderStockHandler(
    IReservationRepository reservations,
    IStockRepository stocks,
    IStockMovementRepository movements,
    IUnitOfWork unitOfWork,
    IDistributedLock distributedLock,
    ICacheService cache,
    ILogger<CancelOrderStockHandler> logger) : ICommandHandler<CancelOrderStockCommand, Unit>
{
    public async Task<Result<Unit>> Handle(CancelOrderStockCommand command, CancellationToken ct)
    {
        // Chỉ để biết cần khóa sản phẩm nào; trạng thái được đọc lại trong khóa
        var seen = await reservations.GetByOrderIdReadOnlyAsync(command.OrderId, ct);
        if (seen is null || IsDone(seen.Status))
            return Result.Success(Unit.Value);

        var productIds = seen.Lines.Select(l => l.ProductId).Distinct().OrderBy(id => id).ToList();
        var locks = new List<IAsyncDisposable>();

        try
        {
            foreach (var productId in productIds)
            {
                var handle = await distributedLock.AcquireAsync(
                    CacheKeys.StockLock(productId),
                    expiry: TimeSpan.FromSeconds(15),
                    wait: TimeSpan.FromSeconds(5), ct);

                if (handle is null)
                {
                    logger.LogWarning("Không lấy được khóa tồn kho cho sản phẩm {ProductId}", productId);
                    return Result.Failure<Unit>(InventoryErrors.LockNotAcquired);
                }

                locks.Add(handle);
            }

            var reservation = await reservations.GetByOrderIdAsync(command.OrderId, ct);
            if (reservation is null || IsDone(reservation.Status))
                return Result.Success(Unit.Value);

            if (reservation.Status is ReservationStatus.Released or ReservationStatus.Expired)
            {
                reservation.MarkCancelled();
                await unitOfWork.SaveChangesAsync(ct);
                return Result.Success(Unit.Value);
            }

            var items = (await stocks.GetByProductIdsAsync(productIds, ct)).ToDictionary(s => s.ProductId);

            if (reservation.Status == ReservationStatus.Pending)
            {
                ReservationStock.ReleaseLines(reservation, items, movements, command.Reason);
                reservation.CancelPending(command.Reason);
            }
            else
            {
                // Cộng một phần rồi đánh dấu xong thì không còn cách chạy lại: thiếu một dòng là không cộng dòng nào
                var missing = reservation.Lines.Where(l => !items.ContainsKey(l.ProductId)).ToList();
                if (missing.Count > 0)
                {
                    foreach (var line in missing)
                        logger.LogError(
                            "Đơn {OrderId} bị hủy nhưng sản phẩm {ProductId} không còn dòng tồn, chưa cộng lại {Quantity}",
                            command.OrderId, line.ProductId, line.Quantity);

                    return Result.Failure<Unit>(InventoryErrors.StockMissing(command.OrderId));
                }

                foreach (var line in reservation.Lines)
                {
                    var stock = items[line.ProductId];
                    stock.ReturnFromCancelledOrder(line.Quantity);

                    // Không ghép lý do hủy: lý do dài bằng đúng độ dài cột ghi chú
                    movements.Add(StockMovement.Log(stock.ProductId, stock.Sku, StockMovementType.Inbound,
                        line.Quantity, stock.QuantityOnHand, command.OrderId.ToString(),
                        $"Hàng về kho do hủy đơn {command.OrderNumber}"));
                }

                reservation.MarkReturned(command.Reason);
            }

            await unitOfWork.SaveChangesAsync(ct);

            foreach (var productId in productIds)
                await cache.RemoveAsync(CacheKeys.Stock(productId), ct);

            logger.LogInformation("Đã xử lý kho cho đơn hủy {OrderId}: giữ chỗ {Status}",
                command.OrderId, reservation.Status);
            return Result.Success(Unit.Value);
        }
        finally
        {
            foreach (var handle in locks) await handle.DisposeAsync();
        }
    }

    private static bool IsDone(ReservationStatus status) =>
        status is ReservationStatus.Cancelled or ReservationStatus.Returned;
}
