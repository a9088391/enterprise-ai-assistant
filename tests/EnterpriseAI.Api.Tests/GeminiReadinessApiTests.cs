using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using System.Collections.Concurrent;

namespace EnterpriseAI.Api.Tests;

public sealed class GeminiReadinessApiTests
{
    private const string Key = "fake-readiness-key-NEVER-LEAK";
    private const string TextReply = """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"OK"}]}}]}""";

    [Fact]
    public async Task Missing_key_blocks_every_chat_mode_without_upstream_requests()
    {
        using var factory = new SetupFactory(null);
        using var client = factory.CreateClient();
        using var setup = await client.GetAsync("/api/setup/gemini");
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.True(setup.Headers.CacheControl?.NoStore);
        using var state = JsonDocument.Parse(await setup.Content.ReadAsStringAsync());
        Assert.Equal("blocked", state.RootElement.GetProperty("state").GetString());
        Assert.Equal("gemini_key_missing", state.RootElement.GetProperty("code").GetString());
        foreach (var mode in new string?[] { null, "general", "knowledge" })
            foreach (var provider in new string?[] { null, "gemini", "mock" })
            {
                using var chat = await client.PostAsJsonAsync("/api/chat", new { message = "private question", mode, provider });
                Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
                Assert.True(chat.Headers.CacheControl?.NoStore);
                using var error = JsonDocument.Parse(await chat.Content.ReadAsStringAsync());
                Assert.Equal("gemini_not_ready", error.RootElement.GetProperty("code").GetString());
            }
        Assert.Equal(0, factory.Handler.Calls);
    }

    [Theory]
    [InlineData("bad key", null, null)]
    [InlineData("bad\r\nkey", null, null)]
    [InlineData(Key, "models/unsafe", null)]
    [InlineData(Key, null, "gemini-embedding-001")]
    public async Task Malformed_configuration_is_blocked_without_paid_requests(string key, string? model, string? embeddingModel)
    {
        using var factory = new SetupFactory(key, model, embeddingModel);
        using var client = factory.CreateClient();
        using var retry = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(retry, "blocked", "gemini_configuration_invalid");
        Assert.Equal(0, factory.Handler.Calls);
    }

    [Fact]
    public async Task Configuration_reload_cannot_open_missing_setup_and_new_host_verifies_changed_settings()
    {
        const string nextKey = "fake-next-host-key";
        const string nextModel = "gemini-next-host-model";
        using (var original = new SetupFactory(null))
        using (var client = original.CreateClient())
        {
            var config = original.Services.GetRequiredService<IConfiguration>();
            config["GEMINI_API_KEY"] = nextKey;
            config["GEMINI_MODEL"] = nextModel;
            config["GEMINI_EMBEDDING_MODEL"] = "gemini-embedding-2";
            using var stillBlocked = await client.PostAsJsonAsync("/api/setup/gemini", new { });
            await AssertState(stillBlocked, "blocked", "gemini_key_missing");
            using var chat = await client.PostAsJsonAsync("/api/chat", new { message = "must stay local" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
            Assert.Equal(0, original.Handler.Calls);
        }
        using var restarted = new SetupFactory(nextKey, nextModel);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        restarted.Handler.Reply = async (request, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return Success(request);
        };
        using var restartedClient = restarted.CreateClient();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var checking = await restartedClient.GetAsync("/api/setup/gemini");
        await AssertState(checking, "checking");
        using var blocked = await restartedClient.PostAsJsonAsync("/api/chat", new { message = "must wait for verification" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        release.TrySetResult();
        using var ready = await restartedClient.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(ready, "ready");
        Assert.Equal(2, restarted.Handler.Calls);
        Assert.EndsWith($"/{nextModel}:generateContent", restarted.Handler.Requests.First().Path);
        using var online = await restartedClient.PostAsJsonAsync("/api/chat", new { message = "now online" });
        Assert.Equal(HttpStatusCode.OK, online.StatusCode);
        Assert.DoesNotContain(nextKey, await online.Content.ReadAsStringAsync());
        Assert.Equal(3, restarted.Handler.Calls);
    }

    [Fact]
    public async Task Startup_checks_both_real_operations_and_default_general_chat_uses_gemini()
    {
        using var factory = new SetupFactory(Key, "configured-generation-model");
        using var client = factory.CreateClient();
        using var checkedResponse = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(checkedResponse, "ready");
        Assert.Equal(2, factory.Handler.Calls);
        var requests = factory.Handler.Requests.ToArray();
        Assert.EndsWith("/configured-generation-model:generateContent", requests[0].Path);
        Assert.EndsWith("/gemini-embedding-2:batchEmbedContents", requests[1].Path);
        using var text = JsonDocument.Parse(requests[0].Body);
        Assert.Equal("Reply with OK.", text.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
        using var vector = JsonDocument.Parse(requests[1].Body);
        var input = Assert.Single(vector.RootElement.GetProperty("requests").EnumerateArray());
        Assert.Equal("models/gemini-embedding-2", input.GetProperty("model").GetString());
        Assert.Equal(768, input.GetProperty("outputDimensionality").GetInt32());
        Assert.Equal("readiness check", input.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
        using var get = await client.GetAsync("/api/setup/gemini");
        await AssertState(get, "ready");
        Assert.Equal(2, factory.Handler.Calls);
        foreach (var mode in new string?[] { null, "general" })
        {
            using var response = await client.PostAsJsonAsync("/api/chat", new { message = "normal user question", mode });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("gemini", body.RootElement.GetProperty("provider").GetString());
            Assert.False(body.RootElement.GetProperty("isMock").GetBoolean());
        }
        using var knowledge = await client.PostAsJsonAsync("/api/chat", new { message = "private knowledge question", mode = "knowledge" });
        Assert.Equal(HttpStatusCode.Unauthorized, knowledge.StatusCode);
        Assert.Equal(4, factory.Handler.Calls);
    }

    [Theory]
    [InlineData(400, "gemini_access_denied", false, 1)]
    [InlineData(401, "gemini_access_denied", false, 1)]
    [InlineData(403, "gemini_access_denied", false, 1)]
    [InlineData(404, "gemini_access_denied", true, 2)]
    [InlineData(429, "gemini_rate_limited", false, 2)]
    [InlineData(503, "gemini_unavailable", true, 3)]
    public async Task Upstream_failure_is_safe_and_retry_recovers_after_shared_cooldown(int status, string code, bool embedding, int calls)
    {
        using var factory = new SetupFactory(Key);
        var failing = true;
        factory.Handler.Reply = (request, _) => Task.FromResult(failing && request.RequestUri!.AbsolutePath.Contains(embedding ? ":batchEmbedContents" : ":generateContent", StringComparison.Ordinal)
            ? new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(Key + " raw-upstream-secret") }
            : Success(request));
        using var client = factory.CreateClient();
        using var first = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(first, "blocked", code);
        Assert.Equal(calls, factory.Handler.Calls);
        failing = false;
        for (var index = 0; index < 3; index++)
        {
            using var get = await client.GetAsync("/api/setup/gemini");
            await AssertState(get, "blocked", code);
            using var retry = await client.PostAsJsonAsync("/api/setup/gemini", new { });
            await AssertState(retry, "blocked", code);
        }
        Assert.Equal(calls, factory.Handler.Calls);
        using var blocked = await client.PostAsJsonAsync("/api/chat", new { message = "must stay local" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        using var recovered = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(recovered, "ready");
        Assert.Equal(calls + 2, factory.Handler.Calls);
        using var chat = await client.PostAsJsonAsync("/api/chat", new { message = "now online" });
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        Assert.Equal(calls + 3, factory.Handler.Calls);
    }

    [Theory]
    [InlineData(false, "gemini_unavailable")]
    [InlineData(true, "gemini_timeout")]
    public async Task Network_failure_and_deadline_block_without_stalling_liveness(bool timeout, string code)
    {
        using var factory = new SetupFactory(Key, timeout: TimeSpan.FromMilliseconds(70));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Handler.Reply = async (_, token) =>
        {
            if (!timeout) throw new HttpRequestException(Key);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            throw new InvalidOperationException();
        };
        using var client = factory.CreateClient();
        using var retry = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(retry, "blocked", code);
        if (timeout) await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, factory.Handler.Calls);
        using var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task Invalid_embedding_charset_blocks_startup_safely_and_retry_recovers_after_cooldown()
    {
        using var factory = new SetupFactory(Key);
        var failing = true;
        factory.Handler.Reply = (request, _) =>
        {
            if (!failing || !request.RequestUri!.AbsolutePath.EndsWith(":batchEmbedContents", StringComparison.Ordinal))
                return Task.FromResult(Success(request));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Key + " raw-upstream-secret")
            };
            response.Content.Headers.ContentType!.CharSet = "invalid-charset-" + Key;
            return Task.FromResult(response);
        };
        using var client = factory.CreateClient();
        using var first = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(first, "blocked", "gemini_invalid_response");
        Assert.Equal(2, factory.Handler.Calls);
        using var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var get = await client.GetAsync("/api/setup/gemini");
        await AssertState(get, "blocked", "gemini_invalid_response");
        Assert.Equal(2, factory.Handler.Calls);
        using var blockedChat = await client.PostAsJsonAsync("/api/chat", new { message = "must stay local" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blockedChat.StatusCode);
        failing = false;
        using var cooldown = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(cooldown, "blocked", "gemini_invalid_response");
        Assert.Equal(2, factory.Handler.Calls);
        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        using var recovered = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(recovered, "ready");
        Assert.Equal(4, factory.Handler.Calls);
        using var chat = await client.PostAsJsonAsync("/api/chat", new { message = "now online" });
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        Assert.DoesNotContain(Key, await chat.Content.ReadAsStringAsync());
        Assert.Equal(5, factory.Handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_native_responses_never_unlock_chat(bool embedding)
    {
        using var factory = new SetupFactory(Key);
        factory.Handler.Reply = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.Contains(embedding ? ":batchEmbedContents" : ":generateContent", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"secret\":\"" + Key + "\"}") }
            : Success(request));
        using var client = factory.CreateClient();
        using var retry = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(retry, "blocked", "gemini_invalid_response");
        using var blocked = await client.PostAsJsonAsync("/api/chat", new { message = "must stay local", provider = "mock" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        Assert.Equal(embedding ? 2 : 1, factory.Handler.Calls);
    }

    [Fact]
    public async Task Concurrent_reads_and_retries_share_startup_verification_and_preserve_health()
    {
        using var factory = new SetupFactory(Key);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Handler.Reply = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(":generateContent", StringComparison.Ordinal))
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return Success(request);
        };
        using var client = factory.CreateClient();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var get = await client.GetAsync("/api/setup/gemini");
        await AssertState(get, "checking");
        using var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var blocked = await client.PostAsJsonAsync("/api/chat", new { message = "must stay local", mode = "knowledge" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        var retries = Enumerable.Range(0, 10).Select(_ => client.PostAsJsonAsync("/api/setup/gemini", new { })).ToArray();
        Assert.Equal(1, factory.Handler.Calls);
        release.TrySetResult();
        foreach (var response in await Task.WhenAll(retries))
        {
            using (response) await AssertState(response, "ready");
        }
        Assert.Equal(2, factory.Handler.Calls);
        using var stable = await client.GetAsync("/api/setup/gemini");
        await AssertState(stable, "ready");
    }

    [Fact]
    public async Task Retry_rejects_browser_form_content_without_calling_upstream()
    {
        using var factory = new SetupFactory(null);
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/api/setup/gemini", new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(0, factory.Handler.Calls);
    }

    [Fact]
    public async Task Closing_one_browser_wait_does_not_cancel_shared_verification()
    {
        using var factory = new SetupFactory(Key);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Handler.Reply = async (request, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return Success(request);
        };
        using var client = factory.CreateClient();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var abandoned = client.PostAsJsonAsync("/api/setup/gemini", new { }, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        release.TrySetResult();
        using var completed = await client.PostAsJsonAsync("/api/setup/gemini", new { });
        await AssertState(completed, "ready");
        Assert.Equal(2, factory.Handler.Calls);
    }

    [Fact]
    public async Task Stopping_backend_cancels_the_shared_upstream_probe()
    {
        await using var factory = new SetupFactory(Key);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Handler.Reply = async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            throw new InvalidOperationException();
        };
        using var client = factory.CreateClient();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await factory.DisposeAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, factory.Handler.Calls);
    }

    private static async Task AssertState(HttpResponseMessage response, string state, string? code = null)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Key, text);
        Assert.DoesNotContain("raw-upstream-secret", text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal(state, body.RootElement.GetProperty("state").GetString());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(3, body.RootElement.EnumerateObject().Count());
    }

    private static HttpResponseMessage Success(HttpRequestMessage request) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(request.RequestUri!.AbsolutePath.EndsWith(":batchEmbedContents", StringComparison.Ordinal)
            ? (object)new { embeddings = new[] { new { values = Enumerable.Range(0, 768).Select(index => index == 0 ? 1f : 0f).ToArray() } } }
            : JsonSerializer.Deserialize<JsonElement>(TextReply))
    };

    private sealed class SetupFactory(string? key, string? model = null, string? embeddingModel = null, TimeSpan? timeout = null) : WebApplicationFactory<Program>
    {
        public SetupHandler Handler { get; } = new() { ExpectedKey = key };
        public SetupClock Clock { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GEMINI_API_KEY"] = key,
                ["GEMINI_MODEL"] = model,
                ["GEMINI_EMBEDDING_MODEL"] = embeddingModel,
                ["DemoAuth:Enabled"] = "false"
            }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddHttpClient("Gemini", client => client.Timeout = timeout ?? TimeSpan.FromSeconds(30))
                    .ConfigurePrimaryHttpMessageHandler(() => Handler);
            });
        }
    }

    private sealed class SetupClock : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref ticks));
        public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
    }

    private sealed class SetupHandler : HttpMessageHandler
    {
        public int Calls;
        public string? ExpectedKey { get; init; } = Key;
        public ConcurrentQueue<(string Path, string Body)> Requests { get; } = new();
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Reply { get; set; } = (request, _) => Task.FromResult(Success(request));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("generativelanguage.googleapis.com", request.RequestUri.Host);
            Assert.Equal("", request.RequestUri.Query);
            Assert.Equal(ExpectedKey, Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Requests.Enqueue((request.RequestUri.AbsolutePath, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return await Reply(request, cancellationToken);
        }
    }
}
