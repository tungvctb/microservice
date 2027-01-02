using BuildingBlocks.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Payment.Domain.Entities;
using Payment.Domain.Repositories;
using Payment.Infrastructure.Persistence;
using Payment.Infrastructure.Persistence.Repositories;

namespace Payment.Tests;

/// <summary>Chen một việc khác vào đúng chỗ đọc dấu hủy, để ép thứ tự đọc và lưu. Mỗi móc chỉ chạy một lần.</summary>
public sealed class TestHooks
{
    private Func<Task>? _beforeMarkerRead;
    private Func<Task>? _afterMarkerRead;

    public void BeforeNextMarkerRead(Func<Task> action) => _beforeMarkerRead = action;
    public void AfterNextMarkerRead(Func<Task> action) => _afterMarkerRead = action;
    private Func<Task>? _lostSaveResponse;

    /// <summary>Lần lưu kế tiếp vẫn ghi được vào DB nhưng phản hồi bị mất, rồi lần gửi lại gặp ghi trùng.</summary>
    public void LoseNextSaveResponse(Func<Task>? meanwhile = null) =>
        _lostSaveResponse = meanwhile ?? (() => Task.CompletedTask);

    public void Reset()
    {
        _beforeMarkerRead = _afterMarkerRead = null;
        _lostSaveResponse = null;
    }

    internal async Task AfterSaveAsync()
    {
        if (Interlocked.Exchange(ref _lostSaveResponse, null) is not { } meanwhile) return;
        await meanwhile();
        throw new DbUpdateConcurrencyException("Mất phản hồi sau khi đã commit");
    }

    internal Task BeforeAsync() => Interlocked.Exchange(ref _beforeMarkerRead, null)?.Invoke() ?? Task.CompletedTask;
    internal Task AfterAsync() => Interlocked.Exchange(ref _afterMarkerRead, null)?.Invoke() ?? Task.CompletedTask;
}

internal sealed class HookedUnitOfWork(PaymentDbContext db, TestHooks hooks) : IUnitOfWork
{
    public async Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        var saved = await db.SaveChangesAsync(ct);
        await hooks.AfterSaveAsync();
        return saved;
    }
}

internal sealed class HookedCancelledOrders(CancelledOrderRepository inner, TestHooks hooks) : ICancelledOrderRepository
{
    public async Task<CancelledOrder?> FindAsync(Guid orderId, CancellationToken ct = default)
    {
        await hooks.BeforeAsync();
        var found = await inner.FindAsync(orderId, ct);
        await hooks.AfterAsync();
        return found;
    }

    public Task<IReadOnlyDictionary<Guid, string>> GetOrderNumbersAsync(IReadOnlyCollection<Guid> orderIds,
        CancellationToken ct = default) => inner.GetOrderNumbersAsync(orderIds, ct);

    public void Add(CancelledOrder order) => inner.Add(order);
}
