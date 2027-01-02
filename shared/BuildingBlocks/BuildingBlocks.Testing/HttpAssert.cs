using System.Net;
using System.Text.Json;
using Xunit;

namespace BuildingBlocks.Testing;

public static class HttpAssert
{
    /// <summary>400 trong envelope chung khi không đọc được dữ liệu gửi lên: chỉ nêu tên trường.</summary>
    public static void InvalidInput((HttpStatusCode Status, JsonElement Body) answer, params string[] fields)
    {
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.True(answer.Body.TryGetProperty("error", out var error), answer.Body.ToString());
        Assert.False(answer.Body.GetProperty("success").GetBoolean());
        Assert.Equal("validation.failed", error.GetProperty("code").GetString());
        Assert.Equal("Dữ liệu gửi lên không hợp lệ.", error.GetProperty("message").GetString());
        Assert.Equal(fields, error.TryGetProperty("details", out var details)
            ? details.EnumerateArray().Select(d => d.GetString()!).ToArray()
            : Array.Empty<string>());

        // Câu gốc của .NET lộ tên kiểu trong code
        var text = answer.Body.ToString();
        Assert.DoesNotContain("System.", text);
        Assert.DoesNotContain("could not be converted", text);
    }
}
