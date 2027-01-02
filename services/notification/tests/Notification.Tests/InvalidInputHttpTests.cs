using BuildingBlocks.Testing;
using Notification.Api.Controllers;

namespace Notification.Tests;

/// <summary>
/// Dữ liệu sai bị chặn trước khi tới controller, nên không cần database. Kiểm rằng phần dựng chung áp
/// cho service khác payment.
/// </summary>
public sealed class InvalidInputHttpTests
{
    [Theory]
    [InlineData("""{"title":"a","body":"b","severity":"abc"}""", "severity")]
    [InlineData("""{"title":"a","body":"b","recipientId":"khong-phai-guid"}""", "recipientId")]
    public async Task Sai_kieu_trong_body_thi_400_validation_failed(string body, string field)
    {
        await using var web = await TestWebHost.StartAsync(typeof(NotificationsController).Assembly);

        HttpAssert.InvalidInput(await web.PostAsync("/api/notifications", body), field);
    }

    [Theory]
    [InlineData("\"Info,Warning\"")]
    [InlineData("1")]
    [InlineData("\"1\"")]
    public async Task Enum_chi_nhan_dung_mot_ten(string severity)
    {
        await using var web = await TestWebHost.StartAsync(typeof(NotificationsController).Assembly);

        HttpAssert.InvalidInput(
            await web.PostAsync("/api/notifications", $$"""{"title":"a","body":"b","severity":{{severity}}}"""),
            "severity");
    }

    [Fact]
    public async Task Thieu_truong_bat_buoc_thi_neu_ten_truong()
    {
        await using var web = await TestWebHost.StartAsync(typeof(NotificationsController).Assembly);

        HttpAssert.InvalidInput(await web.PostAsync("/api/notifications", """{"body":"b"}"""), "title");
    }

    [Fact]
    public async Task Sai_kieu_o_query_thi_400_kem_ten_truong()
    {
        await using var web = await TestWebHost.StartAsync(typeof(NotificationsController).Assembly);

        HttpAssert.InvalidInput(await web.GetAsync("/api/notifications?pageSize=abc"), "pageSize");
    }
}
