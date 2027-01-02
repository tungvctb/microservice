using System.Collections.Concurrent;
using Payment.Domain.Repositories;

namespace Payment.Tests;

public enum GatewayMode
{
    Succeed,
    /// <summary>Cổng trả lời từ chối rõ ràng.</summary>
    Decline,
    /// <summary>Mất kết nối trước khi cổng kịp làm gì.</summary>
    ConnectionLost,
    /// <summary>Cổng đã trả tiền nhưng câu trả lời không về tới nơi.</summary>
    PaidButConnectionLost
}

/// <summary>Cổng thanh toán của test: bật được từ chối, mất kết nối, chậm, và đếm số lệnh đã nhận.</summary>
public sealed class FakePaymentGateway : IPaymentGateway
{
    public const string DeclineReason = "Tài khoản nhận đã đóng";

    private readonly ConcurrentQueue<GatewayChargeRequest> _charges = new();
    private readonly ConcurrentQueue<RefundCall> _refunds = new();
    private volatile TaskCompletionSource? _hold;

    public sealed record RefundCall(string TransactionRef, decimal Amount);

    public GatewayMode ChargeMode { get; set; }
    public GatewayMode RefundMode { get; set; }

    public IReadOnlyList<GatewayChargeRequest> Charges => _charges.ToArray();
    public IReadOnlyList<RefundCall> Refunds => _refunds.ToArray();

    /// <summary>Chạy sau khi cổng nhận lệnh hoàn, trước khi trả lời: chỗ để test chen việc khác vào.</summary>
    public Func<Task>? DuringRefund { get; set; }
    public Func<Task>? DuringCharge { get; set; }

    /// <summary>Giữ mọi lệnh hoàn lại, chưa trả lời, tới khi gọi hàm trả về.</summary>
    public Action HoldRefunds()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hold = hold;
        return () =>
        {
            _hold = null;
            hold.TrySetResult();
        };
    }

    public void Reset()
    {
        ChargeMode = RefundMode = GatewayMode.Succeed;
        DuringRefund = DuringCharge = null;
        _hold = null;
        _charges.Clear();
        _refunds.Clear();
    }

    public async Task<GatewayResult> ChargeAsync(GatewayChargeRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _charges.Enqueue(request);
        if (DuringCharge is { } during) await during();

        return Answer(ChargeMode, $"TXN-{Guid.NewGuid():N}"[..28]);
    }

    public async Task<GatewayResult> RefundAsync(string transactionRef, decimal amount, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _refunds.Enqueue(new RefundCall(transactionRef, amount));
        if (_hold is { } hold) await hold.Task;
        if (DuringRefund is { } during) await during();

        return Answer(RefundMode, $"GW-{Guid.NewGuid():N}"[..20]);
    }

    private static GatewayResult Answer(GatewayMode mode, string reference) => mode switch
    {
        GatewayMode.Succeed => new GatewayResult(true, reference, null),
        GatewayMode.Decline => new GatewayResult(false, null, DeclineReason),
        _ => throw new HttpRequestException("Mất kết nối tới cổng.")
    };
}
