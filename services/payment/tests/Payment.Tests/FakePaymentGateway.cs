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
    private readonly ConcurrentDictionary<string, GatewayResult> _answers = new();
    private readonly ConcurrentDictionary<string, decimal> _paid = new();
    private volatile TaskCompletionSource? _hold;

    public sealed record RefundCall(string TransactionRef, decimal Amount, string Key);

    public GatewayMode ChargeMode { get; set; }
    public GatewayMode RefundMode { get; set; }

    public IReadOnlyList<GatewayChargeRequest> Charges => _charges.ToArray();
    public IReadOnlyList<RefundCall> Refunds => _refunds.ToArray();

    /// <summary>Tổng tiền khách thật sự được trả; gọi lại cùng khóa không trả thêm.</summary>
    public decimal TotalPaid => _paid.Values.Sum();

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
        _answers.Clear();
        _paid.Clear();
    }

    public async Task<GatewayResult> ChargeAsync(GatewayChargeRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _charges.Enqueue(request);
        if (DuringCharge is { } during) await during();

        return Answer(ChargeMode, $"TXN-{Guid.NewGuid():N}"[..28]);
    }

    public async Task<GatewayResult> RefundAsync(string transactionRef, decimal amount, string idempotencyKey,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _refunds.Enqueue(new RefundCall(transactionRef, amount, idempotencyKey));
        if (_hold is { } hold) await hold.Task;
        if (DuringRefund is { } during) await during();

        // Khóa đã có kết quả thì trả đúng kết quả cũ, như cổng thật phải làm
        if (_answers.TryGetValue(idempotencyKey, out var old) && RefundMode != GatewayMode.ConnectionLost)
            return old;

        if (RefundMode == GatewayMode.ConnectionLost) return Answer(RefundMode, "");

        var result = RefundMode == GatewayMode.Decline
            ? new GatewayResult(false, null, DeclineReason)
            : new GatewayResult(true, $"GW-{Guid.NewGuid():N}"[..20], null);
        if (result.Success) _paid.TryAdd(idempotencyKey, amount);
        _answers.TryAdd(idempotencyKey, result);

        if (RefundMode == GatewayMode.PaidButConnectionLost) return Answer(RefundMode, "");
        return _answers[idempotencyKey];
    }

    private static GatewayResult Answer(GatewayMode mode, string reference) => mode switch
    {
        GatewayMode.Succeed => new GatewayResult(true, reference, null),
        GatewayMode.Decline => new GatewayResult(false, null, DeclineReason),
        _ => throw new HttpRequestException("Mất kết nối tới cổng.")
    };
}
