using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using Microsoft.Extensions.Logging;
using EnterpriseAI.Infrastructure.Knowledge;

namespace EnterpriseAI.Api.Tests;

[Collection("Postgres")]
public sealed class GeminiKnowledgeApiTests
{
    private const string Password = "Fake-Local-Test-Password-03!";
    private const string FakeKey = "fake-knowledge-key-NEVER-LEAK";
    private const string Question = "國內出差住宿費最高可以報多少？";
    private const string ManagerQuestion = "主管人事例會多久舉行一次？";
    private const string EmbeddingModel = "gemini-embedding-2";
    private const string EmbeddingPath = "/v1beta/models/gemini-embedding-2:batchEmbedContents";
    private const string GenerationPath = "/v1beta/models/gemini-3.1-flash-lite:generateContent";

    [PostgresTheory]
    [InlineData("manager-a")]
    [InlineData("admin")]
    public async Task Manager_context_is_selected_after_acl_and_cached_private_vectors_stay_hidden_after_identity_switch(string actor)
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        await Login(client, actor);
        using var response = await Ask(client, ManagerQuestion, null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("主管人事例會每月舉行一次。", body.RootElement.GetProperty("answer").GetString());
        Assert.Equal("manager-policy", Assert.Single(body.RootElement.GetProperty("sources").EnumerateArray())
            .GetProperty("documentId").GetString());
        var completion = Assert.Single(factory.Handler.Requests, request => request.Path == GenerationPath);
        using var completionBody = JsonDocument.Parse(completion.Body);
        using var structured = JsonDocument.Parse(completionBody.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString() ?? "");
        var evidence = Assert.Single(structured.RootElement.GetProperty("evidence").EnumerateArray());
        Assert.Equal("主管人事例會每月舉行一次。", evidence.GetProperty("excerpt").GetString());
        Assert.Equal(6, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));

        await Login(client, "employee-a");
        using var hidden = await Ask(client, ManagerQuestion);
        await AssertNoEvidence(hidden, EmbeddingModel);
        Assert.Single(factory.Handler.Requests, request => request.Path == GenerationPath);
        using var embedding = JsonDocument.Parse(factory.Handler.Requests.Last(request => request.Path == EmbeddingPath).Body);
        var inputs = embedding.RootElement.GetProperty("requests");
        Assert.Equal(1, inputs.GetArrayLength());
        Assert.Equal($"task: question answering | query: {ManagerQuestion}", inputs[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
        AssertSafeLogs(factory);
    }

    [PostgresTheory]
    [InlineData(null, "gemini-3.1-flash-lite", EmbeddingModel)]
    [InlineData(" ", "gemini-3.1-flash-lite", EmbeddingModel)]
    [InlineData("bad key", "gemini-3.1-flash-lite", EmbeddingModel)]
    [InlineData("bad\r\nkey", "gemini-3.1-flash-lite", EmbeddingModel)]
    [InlineData(FakeKey, "bad model", EmbeddingModel)]
    [InlineData(FakeKey, "gemini-3.1-flash-lite", "text-embedding-ada-002")]
    [InlineData(FakeKey, "gemini-3.1-flash-lite", "gemini-embedding-001")]
    [InlineData(FakeKey, "gemini-3.1-flash-lite", "models/gemini-embedding-2")]
    public async Task Invalid_backend_configuration_fails_before_any_http_or_paid_cache_write(string? key, string? model, string? embeddingModel)
    {
        using var factory = new TestFactory(key, model, embeddingModel);
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.ServiceUnavailable, "gemini_not_configured");
        Assert.Empty(factory.Handler.Requests);
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Configured_generation_model_is_sent_in_the_native_resource_path()
    {
        const string model = "gemini-3.1-flash-lite-preview";
        using var factory = new TestFactory(model: model);
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(factory.Handler.Requests, request => request.Path == $"/v1beta/models/{model}:generateContent");
    }

    [PostgresTheory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData(" ", " ")]
    public async Task One_key_uses_default_models_for_missing_or_blank_settings(string? model, string? embeddingModel)
    {
        using var factory = new TestFactory(model: model, embeddingModel: embeddingModel);
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(factory.Handler.Requests, request => request.Path == EmbeddingPath);
        Assert.Single(factory.Handler.Requests, request => request.Path == GenerationPath);
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Legacy_key_does_not_configure_gemini_and_legacy_provider_is_rejected_after_authentication()
    {
        using var factory = new TestFactory(key: null);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        factory.Services.GetRequiredService<IConfiguration>()["OPENAI_API_KEY"] = FakeKey;
        using var anonymous = await Ask(client, Question, "openai");
        await AssertError(anonymous, HttpStatusCode.Unauthorized, "authentication_required");
        await Login(client, "employee-a");
        using var missing = await Ask(client, Question);
        await AssertError(missing, HttpStatusCode.ServiceUnavailable, "gemini_not_configured");
        using var legacy = await Ask(client, Question, "openai");
        await AssertError(legacy, HttpStatusCode.BadRequest, "invalid_provider");
        Assert.Empty(factory.Handler.Requests);
    }

    [PostgresFact]
    public async Task Ready_test_seam_preserves_explicit_mock_without_upstream_calls()
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        await Login(client, "manager-a");
        using var omitted = await client.PostAsJsonAsync("/api/chat", new { message = ManagerQuestion, mode = "knowledge", provider = "mock" });
        Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
        foreach (var provider in new string?[] { "mock" })
        {
            using var response = await Ask(client, Question, provider);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("mock", body.RootElement.GetProperty("provider").GetString());
            Assert.True(body.RootElement.GetProperty("isMock").GetBoolean());
        }
        Assert.Empty(factory.Handler.Requests);
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Anonymous_revoked_role_and_logout_are_rejected_before_any_gemini_call()
    {
        using var factory = new TestFactory(verifyReadiness: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var setup = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        using var state = JsonDocument.Parse(await setup.Content.ReadAsStringAsync());
        Assert.Equal("ready", state.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, factory.Handler.Requests.Count);
        using var anonymous = await Ask(client, Question);
        await AssertError(anonymous, HttpStatusCode.Unauthorized, "authentication_required");
        await Login(client, "employee-a");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var user = await db.Users.SingleAsync(user => user.UserName == "employee-a");
        var membership = await db.UserRoles.SingleAsync(role => role.UserId == user.Id);
        db.UserRoles.Remove(membership);
        await db.SaveChangesAsync();
        try
        {
            using var forbidden = await client.PostAsJsonAsync("/api/chat", new
            {
                message = ManagerQuestion,
                mode = "knowledge",
                provider = "gemini",
                roles = new[] { "Admin" }
            });
            await AssertError(forbidden, HttpStatusCode.Forbidden, "knowledge_access_denied");
            using var legacyForbidden = await Ask(client, Question, "openai");
            await AssertError(legacyForbidden, HttpStatusCode.Forbidden, "knowledge_access_denied");
            Assert.Equal(2, factory.Handler.Requests.Count);
        }
        finally
        {
            db.UserRoles.Add(membership);
            await db.SaveChangesAsync();
        }
        using var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var afterLogout = await Ask(client, Question);
        await AssertError(afterLogout, HttpStatusCode.Unauthorized, "authentication_required");
        Assert.Equal(2, factory.Handler.Requests.Count);
        await Login(client, "employee-a");
        using var restored = await Ask(client, Question, null);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        AssertSafeLogs(factory);
    }

    [PostgresTheory]
    [InlineData("GEMINI_API_KEY", "fake-reloaded-key-unverified")]
    [InlineData("GEMINI_MODEL", "gemini-reloaded-model-unverified")]
    [InlineData("GEMINI_EMBEDDING_MODEL", "gemini-embedding-001")]
    public async Task Configuration_reload_keeps_verified_settings_for_general_and_authorized_knowledge(string setting, string value)
    {
        using var factory = new TestFactory(verifyReadiness: true);
        using var client = factory.CreateClient();
        using var setup = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        using var state = JsonDocument.Parse(await setup.Content.ReadAsStringAsync());
        Assert.Equal("ready", state.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, factory.Handler.Requests.Count);
        factory.Services.GetRequiredService<IConfiguration>()[setting] = value;
        using var general = await client.PostAsJsonAsync("/api/chat", new { message = "Reply with OK." });
        Assert.Equal(HttpStatusCode.OK, general.StatusCode);
        Assert.Equal(GenerationPath, factory.Handler.Requests[^1].Path);
        await Login(client, "employee-a");
        using var knowledge = await Ask(client, Question, null);
        Assert.Equal(HttpStatusCode.OK, knowledge.StatusCode);
        Assert.Equal(GenerationPath, factory.Handler.Requests[^1].Path);
        Assert.All(factory.Handler.Requests.Where(request => request.Path.EndsWith(":batchEmbedContents", StringComparison.Ordinal)),
            request => Assert.Equal(EmbeddingPath, request.Path));
        Assert.DoesNotContain(value, string.Join('\n', factory.Handler.Requests.Select(request => request.Body)));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task No_matching_evidence_skips_responses_and_reports_the_actual_embedding_model()
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        await Login(client, "manager-a");
        using var response = await Ask(client, "公司的寵物保險補助上限是多少？");
        await AssertNoEvidence(response, EmbeddingModel);
        Assert.Single(factory.Handler.Requests, request => request.Path == EmbeddingPath);
        Assert.DoesNotContain(factory.Handler.Requests, request => request.Path == GenerationPath);
    }

    [PostgresFact]
    public async Task Model_reports_insufficient_evidence_without_server_citations()
    {
        using var factory = new TestFactory();
        factory.Handler.Answer = "依目前可用資料無法確認。";
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertNoEvidence(response, "actual-knowledge-model");
        Assert.Single(factory.Handler.Requests, request => request.Path == GenerationPath);
    }

    [PostgresTheory]
    [InlineData("依目前可用資料無法確認")]
    [InlineData("依目前可用資料無法確認。現有文件沒有提供這項政策的依據。")]
    public async Task Legacy_insufficient_evidence_text_is_normalized_without_citations(string answer)
    {
        using var factory = new TestFactory();
        factory.Handler.Answer = answer;
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertNoEvidence(response, "actual-knowledge-model");
        Assert.Single(factory.Handler.Requests, request => request.Path == GenerationPath);
    }

    [PostgresTheory]
    [InlineData("目前提供的文件沒有說明這項政策")]
    [InlineData("依目前可用資料無法確認")]
    [InlineData("依目前可用資料無法確認。請洽相關單位確認。")]
    [InlineData("依目前可用資料無法確認，文件未載明。")]
    public async Task Explicit_insufficient_state_normalizes_punctuation_and_explanation(string answer)
    {
        using var factory = new TestFactory();
        factory.Handler.Answer = JsonSerializer.Serialize(new { hasEvidence = false, answer });
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertNoEvidence(response, "actual-knowledge-model");
    }

    [PostgresFact]
    public async Task Supported_flag_cannot_attach_citations_to_an_explicit_insufficient_answer()
    {
        using var factory = new TestFactory();
        factory.Handler.Answer = JsonSerializer.Serialize(new { hasEvidence = true, answer = "依目前可用資料無法確認。文件沒有提供依據。" });
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertNoEvidence(response, "actual-knowledge-model");
    }

    [PostgresTheory]
    [InlineData("任意未標明狀態的回答")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"answer\":\"每晚2,500元\"}")]
    [InlineData("{\"hasEvidence\":true}")]
    [InlineData("{\"hasEvidence\":\"true\",\"answer\":\"每晚2,500元\"}")]
    [InlineData("{\"hasEvidence\":1,\"answer\":\"每晚2,500元\"}")]
    [InlineData("{\"hasEvidence\":null,\"answer\":\"每晚2,500元\"}")]
    [InlineData("{\"hasEvidence\":true,\"answer\":null}")]
    [InlineData("{\"hasEvidence\":true,\"answer\":12}")]
    [InlineData("{\"hasEvidence\":true,\"answer\":\"\\uD800\"}")]
    [InlineData("{\"hasEvidence\":true,\"answer\":\"\"}")]
    [InlineData("{\"hasEvidence\":false,\"answer\":\" \\n \"}")]
    [InlineData("{\"hasEvidence\":true,\"answer\":\"每晚2,500元\",\"hasEvidence\":false}")]
    [InlineData("{\"hasEvidence\":true,\"answer\":\"每晚2,500元\",\"sources\":[]}")]
    [InlineData("{\"hasEvidence\":true,\"answer\":\"每晚2,500元\"")]
    public async Task Invalid_knowledge_status_is_safe_and_never_treated_as_a_supported_answer(string output)
    {
        using var factory = new TestFactory();
        factory.Handler.Answer = output;
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.BadGateway, "gemini_invalid_response");
        Assert.Equal(2, factory.Handler.Requests.Count);
        Assert.Equal(5, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Inner_json_decoding_cannot_bypass_credential_reflection_protection()
    {
        var encoded = string.Concat(FakeKey.Select(character => $"\\u{(int)character:x4}"));
        using var factory = new TestFactory();
        factory.Handler.Answer = "{\"hasEvidence\":true,\"answer\":\"" + encoded + "\"}";
        Assert.DoesNotContain(FakeKey, factory.Handler.Answer);
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.BadGateway, "gemini_invalid_response");
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Upstream_source_metadata_cannot_replace_server_retrieved_citations()
    {
        using var factory = new TestFactory();
        factory.Handler.Respond = (path, _) => path == GenerationPath ? JsonResponse(JsonSerializer.Serialize(new
        {
            modelVersion = "actual-knowledge-model",
            sources = new[] { new { documentId = "manager-policy", title = "主管專用人事規定", excerpt = "主管人事例會每月舉行一次。" } },
            candidates = new[] { new { finishReason = "STOP", content = new { role = "model", parts = new[] { new { text = JsonSerializer.Serialize(new { hasEvidence = true, answer = "國內出差住宿費每晚補助上限 2,500 元。" }) } } } } }
        })) : null;
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(text);
        var source = Assert.Single(json.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Equal("travel-policy", source.GetProperty("documentId").GetString());
        Assert.Equal("國內出差住宿費", source.GetProperty("section").GetString());
        Assert.DoesNotContain("manager-policy", text);
        Assert.DoesNotContain("主管專用人事規定", text);
    }

    [PostgresTheory]
    [InlineData("not-json")]
    [InlineData("root-null")]
    [InlineData("data-object")]
    [InlineData("row-number")]
    [InlineData("row-null")]
    [InlineData("missing-values")]
    [InlineData("extra-item")]
    [InlineData("missing-item")]
    [InlineData("vector-string")]
    [InlineData("dimension-767")]
    [InlineData("dimension-769")]
    [InlineData("value-string")]
    [InlineData("value-null")]
    [InlineData("value-infinite")]
    [InlineData("zero-vector")]
    [InlineData("late-invalid-vector")]
    [InlineData("finite-overflow-norm")]
    [InlineData("finite-underflow-norm")]
    public async Task Malformed_embedding_batch_is_safe_atomic_and_recoverable(string mutation)
    {
        using var factory = new TestFactory();
        factory.Handler.ChangeEmbeddingResponse = body => Mutate(body, mutation);
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.BadGateway, "gemini_invalid_response");
        Assert.Single(factory.Handler.Requests);
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        factory.Handler.ChangeEmbeddingResponse = null;
        using var restored = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal(5, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Batch_vectors_follow_native_request_order_for_public_and_private_queries()
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        await Login(client, "manager-a");
        foreach (var (question, section) in new[] { (Question, "國內出差住宿費"), (ManagerQuestion, "人事例會頻率"), ("高鐵交通費如何核銷？", "高鐵交通費") })
        {
            using var response = await Ask(client, question);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(section, Assert.Single(json.RootElement.GetProperty("sources").EnumerateArray()).GetProperty("section").GetString());
        }
    }

    [PostgresFact]
    public async Task Distinct_embedding_models_are_never_mixed_and_rebuild_clears_only_derived_cache()
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var before = await MockFingerprint(db);
        await Login(client, "manager-a");
        using var first = await Ask(client, ManagerQuestion);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(before, await MockFingerprint(db));
        try
        {
            // 不相容 tag 的快取刻意匹配未知問題；檢索必須只使用目前固定的 Gemini 模型。
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "GeminiKnowledgeEmbeddings" ("Collection", "ChunkId", "Model", "Embedding")
                SELECT "Collection", "ChunkId", 'incompatible-model',
                    (array_fill(0::real, ARRAY[767]) || ARRAY[1::real])::vector
                FROM "GeminiKnowledgeEmbeddings" WHERE "Model" = 'gemini-embedding-2'
                """);
            using var otherModel = await Ask(client, "公司不存在的寵物保險政策？");
            await AssertNoEvidence(otherModel, EmbeddingModel);
            Assert.Equal(12, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
            Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\" WHERE vector_dims(\"Embedding\") <> 768"));
            Assert.Single(factory.Handler.Requests, request => request.Path == GenerationPath);
        }
        finally
        {
            await scope.ServiceProvider.GetRequiredService<KnowledgeIndex>().RebuildAsync(CancellationToken.None);
        }
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        Assert.Equal(before, await MockFingerprint(db));
        Assert.Equal(3, factory.Handler.Requests.Count);
    }

    [PostgresFact]
    public async Task Restart_invalidates_derived_vectors_without_http_and_next_explicit_query_rebuilds_them()
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var first = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(5, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        using var restarted = new TestFactory();
        using var restartedClient = restarted.CreateClient();
        Assert.Empty(restarted.Handler.Requests);
        Assert.Equal(0, await Count(restarted, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        await Login(restartedClient, "employee-a");
        using var second = await Ask(restartedClient, Question);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(5, await Count(restarted, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        Assert.Equal(2, restarted.Handler.Requests.Count);
        Assert.Equal(2, factory.Handler.Requests.Count);
    }

    [PostgresFact]
    public async Task Additive_migration_can_recover_without_modifying_existing_data_or_calling_gemini()
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var before = await PersistentFingerprint(db);
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var migrator = db.GetService<IMigrator>();
        try
        {
            // 僅在專用 fixture 回復本次新表；舊 migration 與全部來源資料維持原狀。
            await migrator.MigrateAsync("20261129170000_AddOpenAiKnowledgeEmbeddings");
            Assert.Equal(0, await Count(factory, "SELECT count(*) FROM information_schema.tables WHERE table_name = 'GeminiKnowledgeEmbeddings'"));
            Assert.Equal(1, await Count(factory, "SELECT count(*) FROM information_schema.tables WHERE table_name = 'OpenAiKnowledgeEmbeddings'"));
            Assert.Equal(before, await PersistentFingerprint(db));
        }
        finally
        {
            await migrator.MigrateAsync();
        }
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM information_schema.tables WHERE table_name = 'GeminiKnowledgeEmbeddings'"));
        Assert.Equal(before, await PersistentFingerprint(db));
        Assert.Equal(applied, (await db.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Empty(factory.Handler.Requests);
    }

    [PostgresTheory]
    [InlineData(429, 429, "gemini_rate_limited", 2)]
    [InlineData(503, 502, "gemini_upstream_error", 2)]
    [InlineData(401, 502, "gemini_upstream_error", 1)]
    public async Task Embedding_http_errors_are_bounded_safe_and_do_not_call_responses(int upstream, int expected, string code, int calls)
    {
        using var factory = new TestFactory();
        factory.Handler.Respond = (path, _) => path == EmbeddingPath ? JsonResponse(FakeKey, (HttpStatusCode)upstream) : null;
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, (HttpStatusCode)expected, code);
        Assert.Equal(calls, factory.Handler.Requests.Count);
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Invalid_embedding_charset_returns_safe_502_without_partial_cache_and_next_request_recovers()
    {
        using var factory = new TestFactory();
        factory.Handler.Respond = (path, _) =>
        {
            if (path != EmbeddingPath) return null;
            var response = JsonResponse(FakeKey + " raw-upstream-secret");
            response.Content.Headers.ContentType!.CharSet = "invalid-charset-" + FakeKey;
            return response;
        };
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.BadGateway, "gemini_invalid_response");
        Assert.DoesNotContain("raw-upstream-secret", await response.Content.ReadAsStringAsync());
        Assert.Single(factory.Handler.Requests);
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        factory.Handler.Respond = null;
        using var recovered = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.True(await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\"") > 0);
        AssertSafeLogs(factory);
    }

    [PostgresTheory]
    [InlineData("malformed")]
    [InlineData("credential-reflection")]
    [InlineData("incomplete")]
    public async Task Knowledge_responses_reuses_safe_parser_without_exposing_partial_or_hostile_output(string failure)
    {
        using var factory = new TestFactory();
        var upstream = failure switch
        {
            "malformed" => "invalid upstream " + FakeKey,
            "credential-reflection" => JsonSerializer.Serialize(new
            {
                modelVersion = FakeKey,
                candidates = new[] { new { finishReason = "STOP", content = new { role = "model", parts = new[] { new { text = "unsafe" } } } } }
            }),
            _ => "{\"candidates\":[{\"finishReason\":\"MAX_TOKENS\"}]}"
        };
        factory.Handler.Respond = (path, _) => path == GenerationPath ? JsonResponse(upstream) : null;
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.BadGateway, failure == "incomplete" ? "gemini_incomplete_response" : "gemini_invalid_response");
        Assert.Equal(2, factory.Handler.Requests.Count);
        Assert.Equal(5, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresTheory]
    [InlineData(EmbeddingPath, 0)]
    [InlineData(GenerationPath, 5)]
    public async Task Each_provider_phase_has_a_safe_timeout_and_cancels_its_handler(string phase, int cacheCount)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new TestFactory(timeout: TimeSpan.FromMilliseconds(50));
        factory.Handler.BeforeReply = async (path, token) =>
        {
            if (path != phase) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
        };
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.GatewayTimeout, "gemini_timeout");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(cacheCount, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Caller_cancellation_during_knowledge_responses_propagates_without_a_retry()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new TestFactory();
        factory.Handler.BeforeReply = async (path, token) =>
        {
            if (path != GenerationPath) return;
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
        };
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var cancellation = new CancellationTokenSource();
        var request = client.PostAsJsonAsync("/api/chat", new { message = Question, mode = "knowledge", provider = "gemini" }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, factory.Handler.Requests.Count);
        Assert.Equal(5, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    [PostgresFact]
    public async Task Embedding_transport_failure_is_safe_and_is_not_retried()
    {
        using var factory = new TestFactory();
        factory.Handler.BeforeReply = (_, _) => throw new HttpRequestException(FakeKey);
        using var client = factory.CreateClient();
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        await AssertError(response, HttpStatusCode.BadGateway, "gemini_unavailable");
        Assert.Single(factory.Handler.Requests);
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
        AssertSafeLogs(factory);
    }

    private static HttpResponseMessage JsonResponse(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    [PostgresFact]
    public async Task Explicit_gemini_embeds_only_readable_documents_and_uses_real_retrieved_context_and_cache()
    {
        using var factory = new TestFactory();
        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Empty(factory.Handler.Requests);
        await Login(client, "employee-a");
        using var response = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("gemini", body.RootElement.GetProperty("provider").GetString());
        Assert.Equal("actual-knowledge-model", body.RootElement.GetProperty("model").GetString());
        Assert.False(body.RootElement.GetProperty("isMock").GetBoolean());
        Assert.Equal("knowledge", body.RootElement.GetProperty("mode").GetString());
        Assert.Equal("測試回答：國內出差住宿費每晚補助上限 2,500 元；超額需要主管核准。", body.RootElement.GetProperty("answer").GetString());
        var source = Assert.Single(body.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Equal("travel-policy", source.GetProperty("documentId").GetString());
        Assert.Equal("國內出差住宿費", source.GetProperty("section").GetString());

        var embedding = Assert.Single(factory.Handler.Requests, request => request.Path == EmbeddingPath);
        using var embeddingBody = JsonDocument.Parse(embedding.Body);
        var batch = embeddingBody.RootElement.GetProperty("requests");
        Assert.Equal(6, batch.GetArrayLength());
        foreach (var entry in batch.EnumerateArray())
        {
            Assert.Equal("models/gemini-embedding-2", entry.GetProperty("model").GetString());
            Assert.Equal(768, entry.GetProperty("outputDimensionality").GetInt32());
            Assert.False(entry.TryGetProperty("taskType", out _));
            Assert.Single(entry.GetProperty("content").GetProperty("parts").EnumerateArray());
        }
        var texts = batch.EnumerateArray().Select(entry => entry.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString()).ToArray();
        Assert.Equal($"task: question answering | query: {Question}", texts[^1]);
        Assert.All(texts.SkipLast(1), text => Assert.StartsWith("title: ", text));
        Assert.Contains("title: 出差管理辦法 | text: 國內出差住宿費每晚補助上限 2,500 元；超額需要主管核准。", texts);
        Assert.DoesNotContain("主管人事例會", string.Join('\n', texts));
        var completion = Assert.Single(factory.Handler.Requests, request => request.Path == GenerationPath);
        using var completionBody = JsonDocument.Parse(completion.Body);
        Assert.False(completionBody.RootElement.TryGetProperty("tools", out _));
        Assert.False(completionBody.RootElement.TryGetProperty("store", out _));
        Assert.Equal("application/json", completionBody.RootElement.GetProperty("generationConfig").GetProperty("responseMimeType").GetString());
        Assert.False(string.IsNullOrWhiteSpace(completionBody.RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString()));
        var input = completionBody.RootElement.GetProperty("contents");
        Assert.Equal(1, input.GetArrayLength());
        Assert.Equal("user", input[0].GetProperty("role").GetString());
        using var structured = JsonDocument.Parse(input[0].GetProperty("parts")[0].GetProperty("text").GetString() ?? "");
        Assert.Equal(Question, structured.RootElement.GetProperty("question").GetString());
        var evidence = Assert.Single(structured.RootElement.GetProperty("evidence").EnumerateArray());
        Assert.Equal(source.GetProperty("excerpt").GetString(), evidence.GetProperty("excerpt").GetString());
        var excerpt = Assert.IsType<string>(evidence.GetProperty("excerpt").GetString());
        Assert.DoesNotContain("高鐵交通費", excerpt);
        Assert.DoesNotContain("主管人事例會", excerpt);
        Assert.Equal(5, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));

        using var repeated = await Ask(client, Question);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        var lastEmbedding = factory.Handler.Requests.Last(request => request.Path == EmbeddingPath);
        using var lastBody = JsonDocument.Parse(lastEmbedding.Body);
        Assert.Equal(1, lastBody.RootElement.GetProperty("requests").GetArrayLength());
        Assert.Equal(5, await Count(factory, "SELECT count(*) FROM \"GeminiKnowledgeEmbeddings\""));
    }

    private static Task<HttpResponseMessage> Ask(HttpClient client, string message, string? provider = "gemini") =>
        client.PostAsJsonAsync("/api/chat", new { message, mode = "knowledge", provider });

    private static Task<string> MockFingerprint(IdentityDbContext db) => db.Database.SqlQueryRaw<string>("""
        SELECT md5(string_agg(row_to_json(c)::text, '' ORDER BY c."Collection", c."ChunkId")) AS "Value" FROM "KnowledgeChunks" c
        """).SingleAsync();

    private static Task<string> PersistentFingerprint(IdentityDbContext db) => db.Database.SqlQueryRaw<string>("""
        SELECT md5(concat(
            (SELECT jsonb_agg(to_jsonb(u) ORDER BY u."Id")::text FROM "AspNetUsers" u),
            (SELECT jsonb_agg(to_jsonb(r) ORDER BY r."Id")::text FROM "AspNetRoles" r),
            (SELECT jsonb_agg(to_jsonb(ur) ORDER BY ur."UserId", ur."RoleId")::text FROM "AspNetUserRoles" ur),
            (SELECT jsonb_agg(to_jsonb(a) ORDER BY a."RequestNo")::text FROM "ApprovalRequests" a),
            (SELECT jsonb_agg(to_jsonb(c) ORDER BY c."Collection", c."ChunkId")::text FROM "KnowledgeChunks" c),
            (SELECT jsonb_agg(to_jsonb(e) ORDER BY e."Collection", e."ChunkId", e."Model")::text FROM "OpenAiKnowledgeEmbeddings" e)
        )) AS "Value"
        """).SingleAsync();

    private static async Task AssertNoEvidence(HttpResponseMessage response, string model)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Empty(body.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Equal("依目前可用資料無法確認。", body.RootElement.GetProperty("answer").GetString());
        Assert.Equal("gemini", body.RootElement.GetProperty("provider").GetString());
        Assert.False(body.RootElement.GetProperty("isMock").GetBoolean());
        Assert.Equal(model, body.RootElement.GetProperty("model").GetString());
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeKey, text);
        Assert.DoesNotContain("主管人事例會", text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal(3, body.RootElement.EnumerateObject().Count());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("traceId").GetString()));
    }

    private static void AssertSafeLogs(TestFactory factory)
    {
        var logs = string.Join('\n', factory.Logs.Messages);
        Assert.DoesNotContain(FakeKey, logs);
        Assert.DoesNotContain(Question, logs);
    }

    private static string Mutate(string body, string mutation)
    {
        if (mutation == "not-json") return "invalid upstream " + FakeKey;
        if (mutation == "root-null") return "null";
        var root = JsonNode.Parse(body)?.AsObject() ?? throw new InvalidOperationException();
        var data = root["embeddings"]?.AsArray() ?? throw new InvalidOperationException();
        var row = data[0]?.AsObject() ?? throw new InvalidOperationException();
        var vector = row["values"]?.AsArray() ?? throw new InvalidOperationException();
        switch (mutation)
        {
            case "data-object": root["embeddings"] = new JsonObject(); break;
            case "row-number": data[0] = 12; break;
            case "row-null": data[0] = null; break;
            case "missing-values": row.Remove("values"); break;
            case "missing-item": data.RemoveAt(data.Count - 1); break;
            case "extra-item": data.Add(data[0]?.DeepClone()); break;
            case "vector-string": row["values"] = "not-floats"; break;
            case "dimension-767": vector.RemoveAt(vector.Count - 1); break;
            case "dimension-769": vector.Add(0); break;
            case "value-string": vector[0] = "not-a-number"; break;
            case "value-null": vector[0] = null; break;
            case "value-infinite": vector[0] = JsonNode.Parse("1e100"); break;
            case "zero-vector": row["values"] = JsonSerializer.SerializeToNode(new float[768]); break;
            case "late-invalid-vector": (data[data.Count - 1] ?? throw new InvalidOperationException())["values"] = JsonSerializer.SerializeToNode(new float[767]); break;
            case "finite-overflow-norm": row["values"] = JsonSerializer.SerializeToNode(Enumerable.Repeat(float.MaxValue, 768).ToArray()); break;
            case "finite-underflow-norm": row["values"] = JsonSerializer.SerializeToNode(Enumerable.Repeat(float.Epsilon, 768).ToArray()); break;
            default: throw new InvalidOperationException("Unknown controlled mutation.");
        }
        return root.ToJsonString();
    }

    private static async Task Login(HttpClient client, string userName)
    {
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { userName, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    private static async Task<long> Count(TestFactory factory, string sql)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private sealed class TestFactory(string? key = FakeKey, string? model = "gemini-3.1-flash-lite",
        string? embeddingModel = EmbeddingModel, TimeSpan? timeout = null, bool verifyReadiness = false) : WebApplicationFactory<Program>
    {
        public FakeHandler Handler { get; } = new();
        public CapturedLogs Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DemoAuth:Enabled"] = "true",
                ["ConnectionStrings:EnterpriseAi"] = Environment.GetEnvironmentVariable("ENTERPRISE_AI_TEST_CONNECTION"),
                ["DEMO_EMPLOYEE_A_PASSWORD"] = Password,
                ["DEMO_EMPLOYEE_B_PASSWORD"] = Password,
                ["DEMO_MANAGER_A_PASSWORD"] = Password,
                ["DEMO_MANAGER_B_PASSWORD"] = Password,
                ["DEMO_ADMIN_PASSWORD"] = Password,
                ["GEMINI_API_KEY"] = key,
                ["GEMINI_MODEL"] = model,
                ["GEMINI_EMBEDDING_MODEL"] = embeddingModel
            }));
            builder.ConfigureServices(services =>
            {
                if (!verifyReadiness) ReadyGeminiTestState.Register(services);
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
                services.AddHttpClient("Gemini", client => client.Timeout = timeout ?? TimeSpan.FromSeconds(30))
                    .ConfigurePrimaryHttpMessageHandler(() => Handler);
            });
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];
        public Func<string, string>? ChangeEmbeddingResponse { get; set; }
        public string? Answer { get; set; }
        public Func<string, string, HttpResponseMessage?>? Respond { get; set; }
        public Func<string, CancellationToken, Task>? BeforeReply { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(FakeKey, Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Assert.Null(request.Headers.Authorization);
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("generativelanguage.googleapis.com", uri.Host);
            Assert.Equal("", uri.Query);
            var body = await (request.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(cancellationToken);
            var path = uri.AbsolutePath;
            Requests.Add((path, body));
            if (BeforeReply is not null) await BeforeReply(path, cancellationToken);
            if (Respond?.Invoke(path, body) is HttpResponseMessage overridden) return overridden;
            using var json = JsonDocument.Parse(body);
            if (path == EmbeddingPath)
            {
                var embeddings = json.RootElement.GetProperty("requests").EnumerateArray().Select(input => new
                {
                    values = Vector(input.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "")
                });
                var result = JsonSerializer.Serialize(new { embeddings });
                return Json(ChangeEmbeddingResponse is null ? result : ChangeEmbeddingResponse(result));
            }
            Assert.StartsWith("/v1beta/models/", path);
            Assert.EndsWith(":generateContent", path);
            var text = json.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString() ?? "";
            if (text == "Reply with OK.")
                return Json("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"OK"}]}}]}""");
            using var structured = JsonDocument.Parse(text);
            var excerpt = structured.RootElement.GetProperty("evidence")[0].GetProperty("excerpt").GetString();
            return Json(JsonSerializer.Serialize(new
            {
                modelVersion = "actual-knowledge-model",
                candidates = new[] { new { finishReason = "STOP", content = new { role = "model", parts = new[] { new { text = Answer ?? JsonSerializer.Serialize(new { hasEvidence = true, answer = $"測試回答：{excerpt}" }) } } } } }
            }));
        }

        private static float[] Vector(string text)
        {
            var vector = new float[768];
            var axis = text.Contains("住宿", StringComparison.Ordinal) ? 0
                : text.Contains("高鐵", StringComparison.Ordinal) ? 1
                : text.Contains("出差申請", StringComparison.Ordinal) ? 2
                : text.Contains("API Key", StringComparison.Ordinal) ? 3
                : text.Contains("內部資料", StringComparison.Ordinal) ? 4
                : text.Contains("主管人事例會", StringComparison.Ordinal) ? 5 : 767;
            vector[axis] = 1;
            return vector;
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENTERPRISE_AI_TEST_CONNECTION")))
                Skip = "Requires the isolated Gemini pgvector fixture.";
        }
    }

    private sealed class PostgresTheoryAttribute : TheoryAttribute
    {
        public PostgresTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENTERPRISE_AI_TEST_CONNECTION")))
                Skip = "Requires the isolated Gemini pgvector fixture.";
        }
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Messages);
        public void Dispose() { }

        private sealed class CaptureLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception) + exception);
        }
    }
}
