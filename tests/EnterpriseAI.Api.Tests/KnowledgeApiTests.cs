using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnterpriseAI.Infrastructure.Identity;
using EnterpriseAI.Infrastructure.Knowledge;
using EnterpriseAI.Application.Knowledge;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Npgsql;
using EnterpriseAI.Api.Contracts;
using EnterpriseAI.Api.Controllers;
using EnterpriseAI.Application.Chat;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;

namespace EnterpriseAI.Api.Tests;

[Collection("Postgres")]
public sealed class KnowledgeApiTests
{
    private const string Password = "Fake-Local-Test-Password-03!";
    private const string Question = "國內出差住宿費最高可以報多少？";
    private const string ManagerQuestion = "主管人事例會多久舉行一次？";

    [PostgresFact]
    public async Task Only_current_managers_and_admins_receive_the_manager_document()
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var anonymous = await Ask(client, ManagerQuestion);
        await AssertError(anonymous, HttpStatusCode.Unauthorized, "authentication_required");
        foreach (var userName in new[] { "manager-a", "admin", "employee-a", "employee-b" })
        {
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName, password = Password });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var response = await Ask(client, ManagerQuestion);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (userName is "manager-a" or "admin")
            {
                Assert.Equal("Mock 示範：主管人事例會每月舉行一次。", body.RootElement.GetProperty("answer").GetString());
                var source = Assert.Single(body.RootElement.GetProperty("sources").EnumerateArray());
                Assert.Equal("manager-policy", source.GetProperty("documentId").GetString());
                Assert.Equal("主管專用人事規定", source.GetProperty("title").GetString());
                Assert.Equal("2026-11-01", source.GetProperty("version").GetString());
                Assert.Equal("人事例會頻率", source.GetProperty("section").GetString());
                Assert.Equal("主管人事例會每月舉行一次。", source.GetProperty("excerpt").GetString());
                Assert.False(string.IsNullOrWhiteSpace(source.GetProperty("chunkId").GetString()));
            }
            else
            {
                Assert.Equal("依目前可用資料無法確認。", body.RootElement.GetProperty("answer").GetString());
                Assert.Empty(body.RootElement.GetProperty("sources").EnumerateArray());
                Assert.DoesNotContain("每月", body.RootElement.ToString());
                Assert.DoesNotContain("manager-policy", body.RootElement.ToString());
                Assert.DoesNotContain("人事例會頻率", body.RootElement.ToString());
            }
        }
        using var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var afterLogout = await Ask(client, ManagerQuestion);
        await AssertError(afterLogout, HttpStatusCode.Unauthorized, "authentication_required");
    }

    [PostgresFact]
    public async Task Client_roles_and_stale_manager_cookie_cannot_elevate_current_database_access()
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var manager = await db.Users.SingleAsync(user => user.UserName == "manager-a");
        using var employeeLogin = await client.PostAsJsonAsync("/api/auth/login", new { userName = "employee-a", password = Password });
        Assert.Equal(HttpStatusCode.OK, employeeLogin.StatusCode);
        using var forged = new HttpRequestMessage(HttpMethod.Post, $"/api/chat?role=Admin&userId={Uri.EscapeDataString(manager.Id)}")
        {
            Content = JsonContent.Create(new
            {
                message = ManagerQuestion,
                mode = "knowledge",
                provider = "mock",
                userId = manager.Id,
                roles = new[] { "Admin", "Manager" }
            })
        };
        forged.Headers.Add("X-Role", "Admin");
        forged.Headers.Add("X-User-Id", manager.Id);
        using var forgedResponse = await client.SendAsync(forged);
        await AssertManagerHidden(forgedResponse);

        using var managerLogin = await client.PostAsJsonAsync("/api/auth/login", new { userName = "manager-a", password = Password });
        Assert.Equal(HttpStatusCode.OK, managerLogin.StatusCode);
        var membership = await db.UserRoles.SingleAsync(role => role.UserId == manager.Id);
        var employeeRole = await db.Roles.SingleAsync(role => role.NormalizedName == "EMPLOYEE");
        var downgradedMembership = new IdentityUserRole<string> { UserId = manager.Id, RoleId = employeeRole.Id };
        db.UserRoles.Remove(membership);
        await db.SaveChangesAsync();
        try
        {
            using var revoked = await Ask(client, ManagerQuestion);
            await AssertError(revoked, HttpStatusCode.Forbidden, "knowledge_access_denied");
            db.UserRoles.Add(downgradedMembership);
            await db.SaveChangesAsync();
            // Cookie 仍帶 Manager 宣告，資料庫降為 Employee 後只能讀共同文件。
            using var downgraded = await Ask(client, ManagerQuestion);
            await AssertManagerHidden(downgraded);
            using var common = await Ask(client, Question);
            Assert.Equal(HttpStatusCode.OK, common.StatusCode);
            using var commonBody = JsonDocument.Parse(await common.Content.ReadAsStringAsync());
            Assert.Contains("2,500 元", commonBody.RootElement.GetProperty("answer").GetString());
        }
        finally
        {
            if (db.Entry(downgradedMembership).State != EntityState.Detached)
                db.UserRoles.Remove(downgradedMembership);
            db.UserRoles.Add(membership);
            await db.SaveChangesAsync();
        }
        using var restored = await Ask(client, ManagerQuestion);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        using var restoredBody = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
        Assert.Equal("Mock 示範：主管人事例會每月舉行一次。", restoredBody.RootElement.GetProperty("answer").GetString());
    }

    [PostgresFact]
    public async Task Allowed_documents_are_filtered_before_ranking_limit_and_answer_composition()
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var index = scope.ServiceProvider.GetRequiredService<KnowledgeIndex>();
        try
        {
            // 專用資料庫令主管與未列白名單文件比共同文件更相似，辨別 LIMIT 後才過濾的錯誤實作。
            await Execute(db, """
                UPDATE "KnowledgeChunks" SET "Embedding" = ARRAY[1,0,0,0,0,0]::real[]::vector
                WHERE "DocumentId" = 'manager-policy';
                UPDATE "KnowledgeChunks" SET "Embedding" = ARRAY[1,0.5,0,0,0,0]::real[]::vector
                WHERE "DocumentId" = 'travel-policy' AND "Section" = '國內出差住宿費';
                INSERT INTO "KnowledgeChunks"
                SELECT 'demo-common-v1', 'unlisted-policy', "Title", "Version", "Section", 'ticket06-unlisted-fixture', "Excerpt", "Embedding"
                FROM "KnowledgeChunks" WHERE "Collection" = 'demo-manager-v1' AND "DocumentId" = 'manager-policy';
                """);
            var ranked = await Rows(db, """
                SELECT "DocumentId" FROM "KnowledgeChunks"
                ORDER BY "Embedding" <=> ARRAY[1,0,0,0,0,0]::real[]::vector, "ChunkId" LIMIT 3
                """);
            Assert.Contains("manager-policy", ranked.Take(2));
            Assert.Contains("unlisted-policy", ranked.Take(2));
            Assert.Equal("travel-policy", ranked[2]);

            using var managerLogin = await client.PostAsJsonAsync("/api/auth/login", new { userName = "manager-a", password = Password });
            Assert.Equal(HttpStatusCode.OK, managerLogin.StatusCode);
            using var managerResponse = await Ask(client, Question);
            Assert.Equal(HttpStatusCode.OK, managerResponse.StatusCode);
            using var managerBody = JsonDocument.Parse(await managerResponse.Content.ReadAsStringAsync());
            Assert.Equal("manager-policy", Assert.Single(managerBody.RootElement.GetProperty("sources").EnumerateArray())
                .GetProperty("documentId").GetString());

            using var employeeLogin = await client.PostAsJsonAsync("/api/auth/login", new { userName = "employee-a", password = Password });
            Assert.Equal(HttpStatusCode.OK, employeeLogin.StatusCode);
            using var employeeResponse = await Ask(client, Question);
            Assert.Equal(HttpStatusCode.OK, employeeResponse.StatusCode);
            var text = await employeeResponse.Content.ReadAsStringAsync();
            using var employeeBody = JsonDocument.Parse(text);
            Assert.Equal("Mock 示範：國內出差住宿費每晚補助上限 2,500 元；超額需要主管核准。",
                employeeBody.RootElement.GetProperty("answer").GetString());
            Assert.Equal("travel-policy", Assert.Single(employeeBody.RootElement.GetProperty("sources").EnumerateArray())
                .GetProperty("documentId").GetString());
            Assert.DoesNotContain("每月", text);
            Assert.DoesNotContain("manager-policy", text);
            Assert.DoesNotContain("unlisted-policy", text);
        }
        finally
        {
            await index.RebuildAsync(CancellationToken.None);
        }
        Assert.Equal(6, (await Rows(db, """SELECT "ChunkId" FROM "KnowledgeChunks" """)).Length);
    }

    private static async Task AssertManagerHidden(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);
        Assert.Equal("依目前可用資料無法確認。", body.RootElement.GetProperty("answer").GetString());
        Assert.Empty(body.RootElement.GetProperty("sources").EnumerateArray());
        Assert.DoesNotContain("每月", text);
        Assert.DoesNotContain("manager-policy", text);
        Assert.DoesNotContain("主管專用人事規定", text);
    }

    [PostgresFact]
    public async Task Request_cancellation_is_not_replaced_with_a_database_unavailable_response()
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var user = await db.Users.SingleAsync(user => user.UserName == "employee-a");
        var chat = scope.ServiceProvider.GetRequiredService<ChatService>();
        var controller = new ChatController(chat, chat, db, scope.ServiceProvider.GetRequiredService<KnowledgeIndex>(),
            NullLogger<ChatController>.Instance, scope.ServiceProvider.GetRequiredService<GeminiKnowledgeService>(),
            new ReadyGeminiTestState())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id)], "test"))
                }
            }
        };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var request = new ChatRequest { Message = Question, Mode = "knowledge", Provider = "mock" };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Send(request, cancellation.Token));
        Assert.IsType<OkObjectResult>((await controller.Send(request, CancellationToken.None)).Result);
    }

    [PostgresTheory]
    [InlineData("AspNetUserRoles")]
    [InlineData("KnowledgeChunks")]
    public async Task Database_failure_is_safe_and_same_actor_recovers_after_dependency_restoration(string table)
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "employee-a", password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await Execute(db, $"ALTER TABLE \"{table}\" RENAME TO \"{table}_KnowledgeFault\"");
        try
        {
            using var failed = await Ask(client, Question);
            await AssertError(failed, HttpStatusCode.ServiceUnavailable, "knowledge_unavailable");
            var text = await failed.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Npgsql", text);
            Assert.DoesNotContain(table, text);
            Assert.DoesNotContain("SELECT", text);
            Assert.DoesNotContain("stack", text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await Execute(db, $"ALTER TABLE \"{table}_KnowledgeFault\" RENAME TO \"{table}\"");
        }
        using var restored = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        using var body = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
        Assert.Contains("2,500 元", body.RootElement.GetProperty("answer").GetString());
        Assert.Single(body.RootElement.GetProperty("sources").EnumerateArray());
    }

    [PostgresTheory]
    [InlineData("API Key 補助上限多少？")]
    [InlineData("高鐵交通費需要主管核准？")]
    [InlineData("國內出差住宿費多久？")]
    public async Task A_known_topic_does_not_support_conditions_from_an_unrelated_chapter(string question)
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "employee-a", password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var response = await Ask(client, question);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("依目前可用資料無法確認。", body.RootElement.GetProperty("answer").GetString());
        Assert.Empty(body.RootElement.GetProperty("sources").EnumerateArray());
    }

    [PostgresTheory]
    [InlineData(Question, "國內出差住宿費")]
    [InlineData("高鐵交通費應如何核銷？", "高鐵交通費")]
    [InlineData("出差申請應在何時送出？", "出差申請")]
    [InlineData("員工可以分享帳號或 API Key 嗎？", "帳號與 API Key")]
    [InlineData("公司內部資料存取應依什麼權限？", "內部資料存取")]
    public async Task Supported_topic_conditions_keep_their_actual_source(string question, string section)
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "employee-a", password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var response = await Ask(client, question);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var source = Assert.Single(body.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Equal(section, source.GetProperty("section").GetString());
        var excerpt = Assert.IsType<string>(source.GetProperty("excerpt").GetString());
        Assert.Contains(excerpt, body.RootElement.GetProperty("answer").GetString());
    }

    [Theory]
    [InlineData("Knowledge", "mock")]
    [InlineData("Knowledge", "gemini")]
    [InlineData("rag", "mock")]
    [InlineData("rag", "gemini")]
    [InlineData("", "mock")]
    [InlineData("", "gemini")]
    public async Task Invalid_modes_are_rejected_before_dispatch_to_either_provider(string mode, string provider)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["GEMINI_API_KEY"] = null })));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = Question, mode, provider });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(3, body.RootElement.EnumerateObject().Count());
        Assert.Equal("invalid_mode", body.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("traceId").GetString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("general")]
    public async Task Default_modes_preserve_anonymous_general_chat(string? mode)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(ReadyGeminiTestState.Register);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["GEMINI_API_KEY"] = null }));
        });
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", mode, provider = "mock" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("general", body.RootElement.GetProperty("mode").GetString());
        Assert.Empty(body.RootElement.GetProperty("sources").EnumerateArray());
    }

    [PostgresFact]
    public async Task Knowledge_requires_current_role_and_returns_only_retrieved_sources_without_external_calls()
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var anonymous = await Ask(client, Question);
        await AssertError(anonymous, HttpStatusCode.Unauthorized, "authentication_required");
        using var legacy = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "mock" });
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        using var legacyBody = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync());
        Assert.Empty(legacyBody.RootElement.GetProperty("sources").EnumerateArray());

        foreach (var userName in new[] { "employee-a", "employee-b", "manager-a", "manager-b", "admin" })
        {
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName, password = Password });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var response = await Ask(client, Question);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var answer = body.RootElement;
            Assert.Contains("Mock 示範", answer.GetProperty("answer").GetString());
            Assert.Contains("每晚", answer.GetProperty("answer").GetString());
            Assert.Contains("2,500 元", answer.GetProperty("answer").GetString());
            Assert.Equal("mock", answer.GetProperty("provider").GetString());
            Assert.True(answer.GetProperty("isMock").GetBoolean());
            Assert.Equal("knowledge", answer.GetProperty("mode").GetString());
            Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("requestId").GetString()));
            var source = Assert.Single(answer.GetProperty("sources").EnumerateArray());
            Assert.Equal("travel-policy", source.GetProperty("documentId").GetString());
            Assert.Equal("出差管理辦法", source.GetProperty("title").GetString());
            Assert.Equal("2026-11-01", source.GetProperty("version").GetString());
            Assert.Equal("國內出差住宿費", source.GetProperty("section").GetString());
            Assert.Contains("2,500 元", source.GetProperty("excerpt").GetString());
            Assert.False(string.IsNullOrWhiteSpace(source.GetProperty("chunkId").GetString()));
        }

        foreach (var question in new[] { "公司的寵物保險補助上限是多少？", "出差中的租車押金", "住宿補助是否涵蓋健身房會員費" })
        {
            using var missing = await Ask(client, question);
            using var missingBody = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
            Assert.Equal("依目前可用資料無法確認。", missingBody.RootElement.GetProperty("answer").GetString());
            Assert.Empty(missingBody.RootElement.GetProperty("sources").EnumerateArray());
        }

        using var rejectedProvider = await client.PostAsJsonAsync("/api/chat",
            new { message = Question, mode = "knowledge", provider = "openai" });
        await AssertError(rejectedProvider, HttpStatusCode.BadRequest, "invalid_provider");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var adminId = (await db.Users.SingleAsync(user => user.UserName == "admin")).Id;
        var membership = await db.UserRoles.SingleAsync(role => role.UserId == adminId);
        db.UserRoles.Remove(membership);
        await db.SaveChangesAsync();
        try
        {
            // 舊 Cookie 與偽造的用戶端角色都不能繞過目前資料庫角色。
            using var denied = await client.PostAsJsonAsync("/api/chat", new
            {
                message = Question,
                mode = "knowledge",
                provider = "mock",
                userId = "employee-a",
                roles = new[] { "Admin" }
            });
            await AssertError(denied, HttpStatusCode.Forbidden, "knowledge_access_denied");
        }
        finally
        {
            db.UserRoles.Add(membership);
            await db.SaveChangesAsync();
        }
        using var restored = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        using var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var afterLogout = await Ask(client, Question);
        await AssertError(afterLogout, HttpStatusCode.Unauthorized, "authentication_required");
    }

    [PostgresFact]
    public async Task Rebuild_is_repeatable_preserves_other_data_and_sources_are_actual_stored_chunks()
    {
        using var factory = new DemoFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var index = scope.ServiceProvider.GetRequiredService<KnowledgeIndex>();
        var chunks = await Rows(db, """
            SELECT concat_ws('|', "Collection", "DocumentId", "Title", "Version", "Section", "ChunkId", "Excerpt", "Embedding"::text)
            FROM "KnowledgeChunks" ORDER BY "Collection", "ChunkId"
            """);
        Assert.Equal(6, chunks.Length);
        Assert.Equal(6, chunks.Distinct().Count());
        Assert.Equal(5, chunks.Count(chunk => chunk.StartsWith("demo-common-v1|", StringComparison.Ordinal)));
        Assert.Single(chunks, chunk => chunk.StartsWith("demo-manager-v1|manager-policy|", StringComparison.Ordinal));
        var identities = await Rows(db, """SELECT row_to_json(u)::text FROM "AspNetUsers" u ORDER BY "Id" """);
        var roles = await Rows(db, """SELECT row_to_json(r)::text FROM "AspNetUserRoles" r ORDER BY "UserId", "RoleId" """);
        var approvals = await Rows(db, """SELECT row_to_json(a)::text FROM "ApprovalRequests" a ORDER BY "RequestNo" """);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var restarted = new DemoFactory();
            using var restartedClient = restarted.CreateClient();
            Assert.Equal(chunks, await Rows(db, """
                SELECT concat_ws('|', "Collection", "DocumentId", "Title", "Version", "Section", "ChunkId", "Excerpt", "Embedding"::text)
                FROM "KnowledgeChunks" ORDER BY "Collection", "ChunkId"
                """));
            Assert.Equal(identities, await Rows(db, """SELECT row_to_json(u)::text FROM "AspNetUsers" u ORDER BY "Id" """));
            Assert.Equal(roles, await Rows(db, """SELECT row_to_json(r)::text FROM "AspNetUserRoles" r ORDER BY "UserId", "RoleId" """));
            Assert.Equal(approvals, await Rows(db, """SELECT row_to_json(a)::text FROM "ApprovalRequests" a ORDER BY "RequestNo" """));
        }

        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "employee-a", password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var answer = await Ask(client, Question);
        using var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
        var source = Assert.Single(body.RootElement.GetProperty("sources").EnumerateArray());
        var stored = Assert.Single((await index.SearchAsync(Question, false, CancellationToken.None)));
        Assert.Equal(stored.DocumentId, source.GetProperty("documentId").GetString());
        Assert.Equal(stored.Title, source.GetProperty("title").GetString());
        Assert.Equal(stored.Version, source.GetProperty("version").GetString());
        Assert.Equal(stored.Section, source.GetProperty("section").GetString());
        Assert.Equal(stored.ChunkId, source.GetProperty("chunkId").GetString());
        Assert.Equal(stored.Excerpt, source.GetProperty("excerpt").GetString());
        Assert.Contains(stored.Excerpt, body.RootElement.GetProperty("answer").GetString());
        Assert.Contains(chunks, chunk => chunk.Contains(stored.ChunkId, StringComparison.Ordinal)
            && chunk.Contains(stored.Excerpt, StringComparison.Ordinal));

        var failing = new KnowledgeIndex(db, new FailingEmbeddingProvider());
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.RebuildAsync(CancellationToken.None));
        // 向量維度錯誤發生於 DELETE 後的 INSERT，交易必須還原整個舊索引。
        var invalidDimensions = new KnowledgeIndex(db, new InvalidDimensionsEmbeddingProvider());
        var failure = await Assert.ThrowsAsync<PostgresException>(() => invalidDimensions.RebuildAsync(CancellationToken.None));
        Assert.Equal("22000", failure.SqlState);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.RebuildAsync(cancelled.Token));
        Assert.Equal(stored, Assert.Single(await index.SearchAsync(Question, false, CancellationToken.None)));
        Assert.Equal(chunks, await Rows(db, """
            SELECT concat_ws('|', "Collection", "DocumentId", "Title", "Version", "Section", "ChunkId", "Excerpt", "Embedding"::text)
            FROM "KnowledgeChunks" ORDER BY "Collection", "ChunkId"
            """));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }

    private static async Task<string[]> Rows(IdentityDbContext db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    private static async Task Execute(IdentityDbContext db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FailingEmbeddingProvider : IEmbeddingProvider
    {
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Controlled embedding failure.");
    }

    private sealed class InvalidDimensionsEmbeddingProvider : IEmbeddingProvider
    {
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken) =>
            Task.FromResult(new float[] { 1, 0, 0, 0, 0, 0, 0 });
    }

    private static Task<HttpResponseMessage> Ask(HttpClient client, string message) =>
        client.PostAsJsonAsync("/api/chat", new { message, mode = "knowledge", provider = "mock" });

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = body.RootElement;
        Assert.Equal(3, error.EnumerateObject().Count());
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("traceId").GetString()));
        Assert.DoesNotContain("2,500", error.ToString());
        Assert.DoesNotContain("chunkId", error.ToString());
    }

    private sealed class DemoFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureServices(services =>
            {
                ReadyGeminiTestState.Register(services);
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DemoAuth:Enabled"] = "true",
                ["ConnectionStrings:EnterpriseAi"] = Environment.GetEnvironmentVariable("ENTERPRISE_AI_TEST_CONNECTION"),
                ["DEMO_EMPLOYEE_A_PASSWORD"] = Password,
                ["DEMO_EMPLOYEE_B_PASSWORD"] = Password,
                ["DEMO_MANAGER_A_PASSWORD"] = Password,
                ["DEMO_MANAGER_B_PASSWORD"] = Password,
                ["DEMO_ADMIN_PASSWORD"] = Password,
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
                Skip = "Requires the isolated pgvector fixture via ENTERPRISE_AI_TEST_CONNECTION.";
        }
    }

    private sealed class PostgresTheoryAttribute : TheoryAttribute
    {
        public PostgresTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENTERPRISE_AI_TEST_CONNECTION")))
                Skip = "Requires the isolated pgvector fixture via ENTERPRISE_AI_TEST_CONNECTION.";
        }
    }
}

[CollectionDefinition("Postgres", DisableParallelization = true)]
public sealed class PostgresCollection;
