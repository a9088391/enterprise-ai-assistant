using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace EnterpriseAI.Api.Tests;

public sealed class AuthApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient client;

    public AuthApiTests(WebApplicationFactory<Program> factory)
    {
        client = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["GEMINI_API_KEY"] = null })))
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [Theory]
    [InlineData("/api/auth/me", "GET")]
    [InlineData("/api/approvals/PR20260038", "GET")]
    [InlineData("/api/auth/logout", "POST")]
    public async Task Anonymous_protected_requests_return_401(string path, string method)
    {
        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        var text = await response.Content.ReadAsStringAsync();
        if (path.StartsWith("/api/approvals", StringComparison.Ordinal))
        {
            Assert.NotEmpty(text);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            using var json = System.Text.Json.JsonDocument.Parse(text);
            Assert.Equal(3, json.RootElement.EnumerateObject().Count());
            Assert.Equal("authentication_required", json.RootElement.GetProperty("code").GetString());
            Assert.Equal("請先登入後再查詢簽核單。", json.RootElement.GetProperty("message").GetString());
            Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("traceId").GetString()));
        }
        else
        {
            Assert.Empty(text);
        }
    }

    [Fact]
    public async Task Demo_login_is_unavailable_without_opt_in()
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "wrong" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Production_ignores_demo_opt_in_and_never_requires_database_or_seed_passwords()
    {
        using var production = new ProductionFactory();
        using var productionClient = production.CreateClient();
        using var health = await productionClient.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var login = await productionClient.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "wrong" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, login.StatusCode);
        using var me = await productionClient.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"userName\":\"admin\"}")]
    [InlineData("{\"userName\":42,\"password\":\"wrong\"}")]
    public async Task Malformed_credentials_have_safe_validation_errors(string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/auth/login", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_credentials", body.RootElement.GetProperty("code").GetString());
    }

    private sealed class ProductionFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["DemoAuth:Enabled"] = "true",
                    ["GEMINI_API_KEY"] = null,
                    ["ConnectionStrings:EnterpriseAi"] = "Host=127.0.0.1;Port=1;Database=must_not_connect;Username=fake;Password=fake"
                }));
        }
    }
}
