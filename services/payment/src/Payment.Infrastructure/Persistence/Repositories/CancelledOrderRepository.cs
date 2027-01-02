using Microsoft.EntityFrameworkCore;
using Npgsql;
using Payment.Domain.Entities;
using Payment.Domain.Repositories;

namespace Payment.Infrastructure.Persistence.Repositories;

public sealed class CancelledOrderRepository(PaymentDbContext db) : ICancelledOrderRepository
{
    public Task<CancelledOrder?> FindAsync(Guid orderId, CancellationToken ct = default) =>
        db.CancelledOrders.AsNoTracking().FirstOrDefaultAsync(o => o.OrderId == orderId, ct);

    public async Task<IReadOnlyDictionary<Guid, string>> GetOrderNumbersAsync(IReadOnlyCollection<Guid> orderIds,
        CancellationToken ct = default) =>
        await db.CancelledOrders.AsNoTracking().Where(o => orderIds.Contains(o.OrderId))
            .ToDictionaryAsync(o => o.OrderId, o => o.OrderNumber, ct);

    public void Add(CancelledOrder order) => db.CancelledOrders.Add(order);
}

public sealed class WriteConflictDetector : IWriteConflictDetector
{
    public bool IsWriteConflict(Exception exception) => exception
        is DbUpdateConcurrencyException
        or DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };
}
