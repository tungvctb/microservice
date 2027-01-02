using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Payment.Infrastructure.Gateways;

namespace Payment.Tests;

/// <summary>Cổng giả lập của service cũng phải chống trùng theo khóa như cổng thật.</summary>
public sealed class SimulatedGatewayTests
{
    [Fact]
    public async Task Hoan_lai_cung_khoa_thi_tra_dung_ket_qua_cu()
    {
        var gateway = new SimulatedPaymentGateway(
            Options.Create(new PaymentGatewayOptions { MinLatencyMs = 0, MaxLatencyMs = 0 }),
            NullLogger<SimulatedPaymentGateway>.Instance);

        var first = await gateway.RefundAsync("TXN", 100_000m, "khoa-1");
        var again = await gateway.RefundAsync("TXN", 100_000m, "khoa-1");
        var other = await gateway.RefundAsync("TXN", 100_000m, "khoa-2");

        Assert.Equal(first, again);
        Assert.NotEqual(first.TransactionRef, other.TransactionRef);
    }
}
