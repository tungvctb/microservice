using System.Net;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Testing;
using Payment.Api.Controllers;
using Payment.Application;
using Payment.Domain.Enums;
using Payment.Infrastructure;
using Payment.Infrastructure.Persistence;
using static Payment.Tests.PaymentTestHost;

namespace Payment.Tests;

/// <summary>Dữ liệu sai gửi qua HTTP thật tới payment-service.</summary>
public sealed class CloseCodHttpTests : IAsyncLifetime
{
    private ServiceTestHost<PaymentDbContext> _host = null!;
    private TestWebHost _web = null!;

    public async Task InitializeAsync()
    {
        _host = await PaymentTestHost.StartAsync();
        _web = await TestWebHost.StartAsync(typeof(PaymentsController).Assembly, builder =>
        {
            builder
                .AddKafkaMessaging("payment-http-test", Array.Empty<string>(),
                    typeof(Payment.Application.DependencyInjection).Assembly)
                .AddPaymentInfrastructure()
                .AddOutboxProcessing<PaymentDbContext>();
            builder.Services.AddPaymentApplication();
        }, _host.Database.ConnectionString);
    }

    public async Task DisposeAsync()
    {
        if (_web is not null) await _web.DisposeAsync();
        if (_host is not null) await _host.DisposeAsync();
    }

    private static string CloseUrl(Guid paymentId, Guid refundId) =>
        $"/api/payments/{paymentId}/refunds/{refundId}/close-cod";

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"\"")]
    [InlineData("1.5")]
    [InlineData("true")]
    [InlineData("{\"a\":1}")]
    [InlineData("[\"NotCollected\"]")]
    public async Task Outcome_sai_thi_400_validation_failed_va_khoan_giu_nguyen(string outcome)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var answer = await _web.PostAsync(CloseUrl(paymentId, refundId), $$"""{"outcome":{{outcome}},"note":"x"}""");

        HttpAssert.InvalidInput(answer, "outcome");
        Assert.Equal(RefundStatus.Due, (await _host.RefundRowAsync(refundId)).Status);
    }

    [Theory]
    [InlineData("\"ReturnedToCustomer,NotCollected\"")]
    [InlineData("\"NotCollected,NotCollected\"")]
    [InlineData("\" NotCollected\"")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("99")]
    [InlineData("\"1\"")]
    public async Task Chi_nhan_dung_mot_ten_khong_nhan_chuoi_gop_hay_so(string outcome)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var answer = await _web.PostAsync(CloseUrl(paymentId, refundId), $$"""{"outcome":{{outcome}},"note":"x"}""");

        HttpAssert.InvalidInput(answer, "outcome");
        Assert.Equal(RefundStatus.Due, (await _host.RefundRowAsync(refundId)).Status);
    }

    [Fact]
    public async Task Doc_ra_van_la_chu()
    {
        var (_, paymentId, _) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var answer = await _web.GetAsync($"/api/payments/{paymentId}");

        var data = answer.Body.GetProperty("data");
        Assert.Equal(("Cod", "Captured", "Due", "OrderCancelled"),
            (data.GetProperty("method").GetString(), data.GetProperty("status").GetString(),
                data.GetProperty("refunds")[0].GetProperty("status").GetString(),
                data.GetProperty("refunds")[0].GetProperty("source").GetString()));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("khong phai json")]
    [InlineData("")]
    public async Task Json_hong_hoac_body_trong_thi_400_validation_failed(string body)
    {
        var answer = await _web.PostAsync(CloseUrl(Guid.NewGuid(), Guid.NewGuid()), body);

        HttpAssert.InvalidInput(answer);
    }

    [Theory]
    [InlineData("needsRefund=abc", "needsRefund")]
    [InlineData("page=abc", "page")]
    [InlineData("status=abc", "status")]
    public async Task Sai_kieu_o_query_thi_400_kem_ten_truong(string query, string field)
    {
        HttpAssert.InvalidInput(await _web.GetAsync($"/api/payments?{query}"), field);
    }

    [Fact]
    public async Task Loi_cua_validator_giu_nguyen_cau()
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var answer = await _web.PostAsync(CloseUrl(paymentId, refundId), """{"outcome":"NotCollected"}""");

        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        var error = answer.Body.GetProperty("error");
        Assert.Equal(("validation.failed", "Nhập ghi chú"),
            (error.GetProperty("code").GetString(), error.GetProperty("message").GetString()));
    }

    [Theory]
    [InlineData("\"ReturnedToCustomer\"", RefundStatus.Succeeded)]
    [InlineData("\"notCollected\"", RefundStatus.NotCollected)]
    public async Task Outcome_dung_van_dong_duoc_khoan(string outcome, RefundStatus expected)
    {
        var (_, paymentId, refundId) = await _host.CancelledPaidAsync(PaymentMethod.Cod);

        var answer = await _web.PostAsync(CloseUrl(paymentId, refundId), $$"""{"outcome":{{outcome}},"note":"x"}""");

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal(expected, (await _host.RefundRowAsync(refundId)).Status);
    }
}
