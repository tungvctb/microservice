using System.Net;
using BuildingBlocks.Testing;
using Order.Api.Controllers;

namespace Order.Tests;

/// <summary>Dữ liệu đặt hàng sai bị chặn trước khi tới controller, nên không cần database.</summary>
public sealed class InvalidInputHttpTests
{
    [Fact]
    public async Task Thieu_truong_long_nhau_thi_moi_doan_cua_ten_truong_viet_thuong_chu_dau()
    {
        await using var web = await TestWebHost.StartAsync(typeof(OrdersController).Assembly);

        var answer = await web.PostAsync("/api/orders", """{"lines":[],"shippingAddress":{}}""");

        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        var details = answer.Body.GetProperty("error").GetProperty("details").EnumerateArray()
            .Select(d => d.GetString()!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[]
        {
            "shippingAddress.city", "shippingAddress.district", "shippingAddress.phone",
            "shippingAddress.recipientName", "shippingAddress.street", "shippingAddress.ward"
        }, details);
    }

    [Theory]
    [InlineData("\"CreditCard,Cod\"")]
    [InlineData("0")]
    [InlineData("\"1\"")]
    public async Task Phuong_thuc_thanh_toan_chi_nhan_dung_mot_ten(string method)
    {
        await using var web = await TestWebHost.StartAsync(typeof(OrdersController).Assembly);

        var answer = await web.PostAsync("/api/orders", $$"""{"lines":[],"paymentMethod":{{method}}}""");

        HttpAssert.InvalidInput(answer, "paymentMethod");
    }
}
