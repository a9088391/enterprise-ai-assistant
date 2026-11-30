using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EnterpriseAI.Api.Tests;

[Collection("Postgres")]
public sealed class AuthPostgresTests
{
    private const string Password = "Fake-Local-Test-Password-03!";
    private static readonly (string Name, string Department, string Role)[] Accounts =
    [
        ("employee-a", "Engineering", "Employee"),
        ("employee-b", "Finance", "Employee"),
        ("manager-a", "Engineering", "Manager"),
        ("manager-b", "Finance", "Manager"),
        ("admin", "Administration", "Admin")
    ];

    [PostgresFact]
    public async Task Approval_owner_can_read_database_status()
    {
        using var factory = new DemoFactory(Password);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "employee-a", password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var seeded = await db.ApprovalRequests.AsNoTracking().SingleAsync();
        var owner = await db.Users.AsNoTracking().SingleAsync(user => user.UserName == "employee-a");
        Assert.Equal(owner.Id, seeded.OwnerUserId);
        Assert.Equal("Engineering", seeded.Department);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        using var response = await ReadWithoutWrites(client, db, "/api/approvals/PR20260038");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(4, json.RootElement.EnumerateObject().Count());
        Assert.Equal("PR20260038", json.RootElement.GetProperty("requestNo").GetString());
        Assert.Equal("Pending", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("currentStep").GetInt32());
        Assert.Equal("部門主管", json.RootElement.GetProperty("currentStepName").GetString());
    }

    [PostgresFact]
    public async Task Approval_access_uses_current_identity_owner_department_and_role()
    {
        using var factory = new DemoFactory(Password);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        using var anonymous = await ReadWithoutWrites(client, db, "/api/approvals/PR20260038");
        await AssertAuthenticationRequired(anonymous);

        await LoginAs(client, "employee-a");
        using var allowed = await ReadWithoutWrites(client, db, "/api/approvals/PR20260038");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var ownerId = (await db.Users.AsNoTracking().SingleAsync(user => user.UserName == "employee-a")).Id;
        await AssertDenied(client, db, "/api/approvals/UNKNOWN");

        // 同一個 Cookie 容器切換身分後，偽造查詢參數也不能沿用前一位員工的讀取權限。
        await LoginAs(client, "employee-b");
        await AssertDenied(client, db, "/api/approvals/PR20260038");
        await AssertDenied(client, db,
            $"/api/approvals/PR20260038?userId={Uri.EscapeDataString(ownerId)}&role=Employee&department=Engineering");
        await AssertDenied(client, db, "/api/approvals/UNKNOWN");
        foreach (var userName in new[] { "manager-a", "manager-b", "admin" })
        {
            await LoginAs(client, userName);
            await AssertDenied(client, db, "/api/approvals/PR20260038");
        }

        var employeeB = await db.Users.SingleAsync(user => user.UserName == "employee-b");
        employeeB.Department = "Engineering";
        await db.SaveChangesAsync();
        try
        {
            await LoginAs(client, "employee-b");
            await AssertDenied(client, db, "/api/approvals/PR20260038");
        }
        finally
        {
            employeeB.Department = "Finance";
            await db.SaveChangesAsync();
        }

        await LoginAs(client, "employee-a");
        var owner = await db.Users.SingleAsync(user => user.Id == ownerId);
        owner.Department = "Finance";
        await db.SaveChangesAsync();
        try
        {
            await AssertDenied(client, db, "/api/approvals/PR20260038");
        }
        finally
        {
            owner.Department = "Engineering";
            await db.SaveChangesAsync();
        }

        var membership = await db.UserRoles.SingleAsync(userRole => userRole.UserId == ownerId);
        db.UserRoles.Remove(membership);
        await db.SaveChangesAsync();
        try
        {
            // Cookie 仍帶舊 Employee 宣告時，撤銷的資料庫角色必須立即使查詢失效。
            await AssertDenied(client, db, "/api/approvals/PR20260038");
        }
        finally
        {
            db.UserRoles.Add(membership);
            await db.SaveChangesAsync();
        }

        using var restored = await ReadWithoutWrites(client, db, "/api/approvals/PR20260038");
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        using var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var loggedOut = await ReadWithoutWrites(client, db, "/api/approvals/PR20260038");
        await AssertAuthenticationRequired(loggedOut);
    }

    [PostgresFact]
    public async Task Approval_seed_preserves_existing_database_values_after_restart()
    {
        using var factory = new DemoFactory(Password);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var approval = await db.ApprovalRequests.SingleAsync(row => row.RequestNo == "PR20260038");
        var originalOwner = approval.OwnerUserId;
        approval.OwnerUserId = (await db.Users.SingleAsync(user => user.UserName == "employee-b")).Id;
        approval.Department = "Finance";
        approval.Status = "Approved";
        approval.CurrentStep = 3;
        approval.CurrentStepName = "測試後續關卡";
        await db.SaveChangesAsync();
        try
        {
            var before = await ApprovalFingerprint(db);
            using var restarted = new DemoFactory("Different-Fake-Password-03!");
            using var restartedClient = restarted.CreateClient();
            using var restartedScope = restarted.Services.CreateScope();
            var restartedDb = restartedScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            Assert.Equal(before, await ApprovalFingerprint(restartedDb));
            Assert.Equal(1, await restartedDb.ApprovalRequests.CountAsync());
            Assert.Empty(await restartedDb.Database.GetPendingMigrationsAsync());
            await LoginAs(restartedClient, "employee-a");
            await AssertDenied(restartedClient, restartedDb, "/api/approvals/PR20260038");
            await LoginAs(restartedClient, "employee-b");
            using var response = await ReadWithoutWrites(restartedClient, restartedDb, "/api/approvals/PR20260038");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("Approved", json.RootElement.GetProperty("status").GetString());
            Assert.Equal(3, json.RootElement.GetProperty("currentStep").GetInt32());
            Assert.Equal("測試後續關卡", json.RootElement.GetProperty("currentStepName").GetString());
        }
        finally
        {
            approval.OwnerUserId = originalOwner;
            approval.Department = "Engineering";
            approval.Status = "Pending";
            approval.CurrentStep = 2;
            approval.CurrentStepName = "部門主管";
            await db.SaveChangesAsync();
        }
    }

    private static async Task AssertAuthenticationRequired(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        var text = await response.Content.ReadAsStringAsync();
        Assert.NotEmpty(text);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(text);
        Assert.Equal(3, json.RootElement.EnumerateObject().Count());
        Assert.Equal("authentication_required", json.RootElement.GetProperty("code").GetString());
        Assert.Equal("請先登入後再查詢簽核單。", json.RootElement.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("traceId").GetString()));
    }

    private static async Task LoginAs(HttpClient client, string userName)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task AssertDenied(HttpClient client, IdentityDbContext db, string path)
    {
        using var response = await ReadWithoutWrites(client, db, path);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = json.RootElement;
        Assert.Equal(3, error.EnumerateObject().Count());
        Assert.Equal("approval_access_denied", error.GetProperty("code").GetString());
        Assert.Equal("無權限查詢此簽核單。", error.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("traceId").GetString()));
    }

    private static async Task<HttpResponseMessage> ReadWithoutWrites(HttpClient client, IdentityDbContext db, string path)
    {
        var before = await ApprovalFingerprint(db);
        var response = await client.GetAsync(path);
        Assert.Equal(before, await ApprovalFingerprint(db));
        return response;
    }

    private static Task<string> ApprovalFingerprint(IdentityDbContext db) =>
        // xmin 連同欄位內容比對，可察覺寫入後又改回原值的 UPDATE。
        db.Database.SqlQueryRaw<string>("""
            SELECT COALESCE(jsonb_agg(to_jsonb(row) || jsonb_build_object('xmin', row.xmin::text)
                ORDER BY row."RequestNo")::text, '[]') AS "Value"
            FROM "ApprovalRequests" AS row
            """).SingleAsync();

    [PostgresFact]
    public async Task Real_identity_migration_login_switch_logout_and_restart_preserve_users()
    {
        Dictionary<string, string?> hashes;
        using (var factory = new DemoFactory(Password))
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            using var unauthenticated = await client.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            using var wrong = await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "incorrect" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            using var unknown = await client.PostAsJsonAsync("/api/auth/login", new { userName = "nobody", password = Password });
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
            foreach (var origin in new[] { "http://other.localhost", "http://localhost:9999", "https://localhost", "null" })
            {
                using var foreignLogin = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
                {
                    Content = JsonContent.Create(new { userName = "admin", password = Password })
                };
                foreignLogin.Headers.Add("Origin", origin);
                using var deniedLogin = await client.SendAsync(foreignLogin);
                Assert.Equal(HttpStatusCode.Forbidden, deniedLogin.StatusCode);
            }
            client.DefaultRequestHeaders.Add("Origin", "http://localhost");
            foreach (var account in Accounts)
            {
                using var login = await client.PostAsJsonAsync("/api/auth/login", new
                {
                    userName = account.Name,
                    password = Password,
                    userId = "admin",
                    roles = new[] { "Admin" },
                    department = "Forged"
                });
                Assert.Equal(HttpStatusCode.OK, login.StatusCode);
                var cookie = login.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("EnterpriseAI.Session="));
                Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.True(login.Headers.CacheControl?.NoStore);
                var loggedIn = await ReadUser(login, account);
                using var me = await client.GetAsync("/api/auth/me");
                Assert.Equal(HttpStatusCode.OK, me.StatusCode);
                Assert.Equal(loggedIn, await ReadUser(me, account));
                using var chat = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "mock" });
                Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
                using var answer = JsonDocument.Parse(await chat.Content.ReadAsStringAsync());
                Assert.Equal("mock", answer.RootElement.GetProperty("provider").GetString());
            }

            foreach (var origin in new[] { "http://other.localhost", "http://localhost:9999", "https://localhost", "null" })
            {
                using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
                crossOrigin.Headers.Add("Origin", origin);
                using var denied = await client.SendAsync(crossOrigin);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }
            using var stillLoggedIn = await client.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.OK, stillLoggedIn.StatusCode);
            using var logout = await client.PostAsync("/api/auth/logout", null);
            Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            using var loggedOut = await client.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, loggedOut.StatusCode);

            using var httpsClient = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            using var secureLogin = await httpsClient.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = Password });
            Assert.Equal(HttpStatusCode.OK, secureLogin.StatusCode);
            Assert.Contains("secure", secureLogin.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("EnterpriseAI.Session=")), StringComparison.OrdinalIgnoreCase);
            using var remoteHttp = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://demo.example") });
            using var insecureLogin = await remoteHttp.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = Password });
            Assert.Equal(HttpStatusCode.Forbidden, insecureLogin.StatusCode);

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Equal(5, await db.Users.CountAsync());
            hashes = await db.Users.ToDictionaryAsync(user => user.Id, user => user.PasswordHash);
            Assert.All(hashes.Values, hash => Assert.NotEqual(Password, hash));
        }

        // 以不同設定重啟，證明 Seed 不會重設既有使用者憑證。
        using var restarted = new DemoFactory("Different-Fake-Password-03!");
        using var afterRestart = restarted.CreateClient();
        foreach (var account in Accounts)
        {
            using var login = await afterRestart.PostAsJsonAsync("/api/auth/login", new { userName = account.Name, password = Password });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            await ReadUser(login, account);
        }
        using var restartedScope = restarted.Services.CreateScope();
        var restartedDb = restartedScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var persistedHashes = await restartedDb.Users.ToDictionaryAsync(user => user.Id, user => user.PasswordHash);
        Assert.Equal(hashes.OrderBy(pair => pair.Key), persistedHashes.OrderBy(pair => pair.Key));
    }

    private static async Task<string> ReadUser(HttpResponseMessage response, (string Name, string Department, string Role) account)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Password, text);
        using var json = JsonDocument.Parse(text);
        var user = json.RootElement;
        Assert.Equal(account.Name, user.GetProperty("userName").GetString());
        Assert.Equal(account.Name, user.GetProperty("displayName").GetString());
        Assert.Equal(account.Department, user.GetProperty("department").GetString());
        Assert.Equal(account.Role, Assert.Single(user.GetProperty("roles").EnumerateArray()).GetString());
        Assert.False(string.IsNullOrEmpty(user.GetProperty("userId").GetString()));
        return user.GetProperty("userId").GetString() ?? string.Empty;
    }

    private sealed class DemoFactory(string password) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureServices(ReadyGeminiTestState.Register);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DemoAuth:Enabled"] = "true",
                ["ConnectionStrings:EnterpriseAi"] = Environment.GetEnvironmentVariable("ENTERPRISE_AI_TEST_CONNECTION"),
                ["DEMO_EMPLOYEE_A_PASSWORD"] = password,
                ["DEMO_EMPLOYEE_B_PASSWORD"] = password,
                ["DEMO_MANAGER_A_PASSWORD"] = password,
                ["DEMO_MANAGER_B_PASSWORD"] = password,
                ["DEMO_ADMIN_PASSWORD"] = password,
                ["GEMINI_API_KEY"] = null,
                ["GEMINI_MODEL"] = null
            }));
        }
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENTERPRISE_AI_TEST_CONNECTION")))
                Skip = "Requires the isolated Ticket 03 PostgreSQL fixture via ENTERPRISE_AI_TEST_CONNECTION.";
        }
    }
}
