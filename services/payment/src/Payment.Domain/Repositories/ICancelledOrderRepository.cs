using Payment.Domain.Entities;

namespace Payment.Domain.Repositories;

public interface ICancelledOrderRepository
{
    /// <summary>Luôn đọc từ DB, không lấy bản đang track.</summary>
    Task<CancelledOrder?> FindAsync(Guid orderId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, string>> GetOrderNumbersAsync(IReadOnlyCollection<Guid> orderIds,
        CancellationToken ct = default);
    void Add(CancelledOrder order);
}

/// <summary>Lần lưu hỏng vì người khác vừa ghi: xung đột phiên bản dòng hoặc trùng khóa duy nhất.</summary>
public interface IWriteConflictDetector
{
    bool IsWriteConflict(Exception exception);
}
