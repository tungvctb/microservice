using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace BuildingBlocks.Testing;

/// <summary>
/// Controller của một service chạy trên Kestrel thật (cổng ngẫu nhiên, chỉ loopback), với phần dựng chung
/// AddServiceDefaults và JWT. Không chạy consumer hay outbox.
/// </summary>
public sealed class TestWebHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestWebHost(WebApplication app, HttpClient client)
    {
        _app = app;
        Client = client;
    }

    /// <summary>Đã gắn sẵn token của một người vai Manager.</summary>
    public HttpClient Client { get; }

    /// <param name="controllers">Assembly của project Api.</param>
    /// <param name="configure">Đăng ký phần còn lại của service, khi request cần chạy tới controller.</param>
    /// <param name="connectionString">
    /// Database tạm. Bỏ trống thì trỏ vào cổng không ai nghe, để appsettings.json của service không được dùng.
    /// </param>
    public static async Task<TestWebHost> StartAsync(Assembly controllers,
        Action<WebApplicationBuilder>? configure = null, string? connectionString = null)
    {
        var signingKey = Convert.ToHexString(Guid.NewGuid().ToByteArray()) +
                         Convert.ToHexString(Guid.NewGuid().ToByteArray());

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        // Ghi đè trước khi đăng ký bất cứ thứ gì
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = connectionString ?? "Host=127.0.0.1;Port=9;Username=none",
            ["Kafka:BootstrapServers"] = "127.0.0.1:9",
            ["Jwt:SecretKey"] = signingKey
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.AddServiceDefaults("test").AddJwtAuthentication();
        builder.Services.AddControllers().AddApplicationPart(controllers);
        configure?.Invoke(builder);

        foreach (var service in builder.Services.Where(s => s.ServiceType == typeof(IHostedService)
                     && s.ImplementationType?.Namespace?.StartsWith("BuildingBlocks") == true).ToList())
            builder.Services.Remove(service);

        var app = builder.Build();
        app.UseServiceDefaults();
        await app.StartAsync();

        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            "ecommerce-identity", "ecommerce-api",
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.Role, "Manager")
            },
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return new TestWebHost(app, client);
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string url) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, url));

    public Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string url, string json) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpRequestMessage request)
    {
        using var response = await Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}
