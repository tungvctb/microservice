using Microsoft.Extensions.DependencyInjection;
using Payment.Domain.Repositories;

namespace Payment.Application.Common;

/// <summary>
/// Chạy một việc đọc rồi ghi trên scope riêng, gặp ghi trùng thì làm lại từ đầu bằng scope khác.
/// Không làm lại trên cùng DbContext: lần lưu hỏng để lại dòng outbox, lưu tiếp là event bị ghi hai lần.
/// </summary>
public sealed class FreshScope(IServiceScopeFactory scopes, IWriteConflictDetector conflicts)
{
    private const int MaxAttempts = 10;

    public async Task<T> RunAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                return await work(scope.ServiceProvider);
            }
            catch (Exception ex) when (attempt < MaxAttempts && conflicts.IsWriteConflict(ex))
            {
            }
        }
    }
}
