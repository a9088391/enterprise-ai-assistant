using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EnterpriseAI.Api.Tests;

public sealed class GeminiChatApiTests
{
    private const string FakeKey = "fake-test-key-NEVER-LEAK";
    private const string FakeModel = "gemini-3.1-flash-lite";
    private const string Success = """
        {"modelVersion":"actual-model-snapshot","candidates":[
          {"finishReason":"STOP","content":{"role":"model","parts":[
            {"text":"第一段"},{"thought":true,"text":"ignored-thought"},
            {"functionCall":{"name":"ignored"}},{"text":"第二段"},{"text":"第三段"}]}},
          {"finishReason":"STOP","content":{"role":"model","parts":[{"text":"ignored-alternative"}]}}]}
        """;

    [Theory]
    [InlineData("mock")]
    public async Task Mock_is_used_without_upstream_calls_even_when_credentials_are_configured(string? provider)
    {
        using var factory = CreateFactory((_, _) => throw new InvalidOperationException("Unexpected upstream request"));
        using var client = factory.CreateClient();
        object request = provider is null ? new { message = "什麼是冪等性？" }
            : new { message = "什麼是冪等性？", provider };
        using var response = await client.PostAsJsonAsync("/api/chat", request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("mock", body.RootElement.GetProperty("provider").GetString());
        Assert.Equal("mock-v1", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("isMock").GetBoolean());
        Assert.Equal(0, factory.Handler.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Gemini")]
    [InlineData("other")]
    [InlineData("openai")]
    [InlineData(" gemini ")]
    public async Task Unknown_provider_is_rejected_without_an_upstream_call(string provider)
    {
        using var factory = CreateFactory((_, _) => throw new InvalidOperationException("Unexpected upstream request"));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider });

        await AssertError(response, HttpStatusCode.BadRequest, "invalid_provider");
        Assert.Equal(0, factory.Handler.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Missing_key_returns_503_without_an_upstream_call(string? key)
    {
        using var factory = CreateFactory((_, _) => throw new InvalidOperationException("Unexpected upstream request"), key);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });
        await AssertError(response, HttpStatusCode.ServiceUnavailable, "gemini_not_configured");
        Assert.Equal(0, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task One_key_uses_the_default_generation_model_for_missing_or_blank_model(string? model)
    {
        using var factory = CreateFactory((request, _) =>
        {
            Assert.Equal($"https://generativelanguage.googleapis.com/v1beta/models/{FakeModel}:generateContent", request.RequestUri?.AbsoluteUri);
            return Task.FromResult(JsonResponse(Success.Replace("\"modelVersion\":\"actual-model-snapshot\",", "", StringComparison.Ordinal)));
        }, model: model);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(FakeModel, json.RootElement.GetProperty("model").GetString());
        Assert.Equal(1, factory.Handler.Calls);
    }

    [Theory]
    [InlineData("bad model")]
    [InlineData("models/gemini-3.1-flash-lite")]
    [InlineData("ft:model:other")]
    [InlineData("gemini?key=unsafe")]
    public async Task Unsafe_model_resource_is_rejected_before_dispatch(string model)
    {
        using var factory = CreateFactory((_, _) => throw new InvalidOperationException("Unexpected upstream request"), model: model);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });
        await AssertError(response, HttpStatusCode.ServiceUnavailable, "gemini_not_configured");
        Assert.Equal(0, factory.Handler.Calls);
    }

    [Theory]
    [InlineData(FakeKey + "\r\nInjected-Header: unsafe")]
    [InlineData(FakeKey + " unsafe")]
    [InlineData(FakeKey + "\u200b")]
    [InlineData("\ufeff" + FakeKey)]
    [InlineData(FakeKey + "\u201d")]
    [InlineData(FakeKey + "\"")]
    [InlineData(FakeKey + "=suffix")]
    [InlineData(FakeKey + ":suffix")]
    [InlineData("===")]
    public async Task Unsafe_api_key_configuration_returns_503_without_an_upstream_call(string key)
    {
        using var factory = CreateFactory((_, _) => throw new InvalidOperationException("Unexpected upstream request"), key);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        await AssertError(response, HttpStatusCode.ServiceUnavailable, "gemini_not_configured");
        Assert.Equal(0, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Theory]
    [InlineData("fakeAZaz09-_")]
    [InlineData("fakeAZaz09-_LongKey")]
    public async Task Valid_google_api_key_characters_are_accepted(string key)
    {
        using var factory = CreateFactory((request, _) =>
        {
            Assert.Equal(key, Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Assert.Equal("", request.RequestUri?.Query);
            return Task.FromResult(JsonResponse(Success));
        }, key);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(key, await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(key, string.Join('\n', factory.Logs.Messages));
        Assert.Equal(1, factory.Handler.Calls);
    }

    [Theory]
    [InlineData("\"MAX_TOKENS\"", "gemini_incomplete_response")]
    [InlineData("\"SAFETY\"", "gemini_blocked_response")]
    [InlineData("\"RECITATION\"", "gemini_blocked_response")]
    [InlineData("\"OTHER\"", "gemini_incomplete_response")]
    [InlineData("\"FINISH_REASON_UNSPECIFIED\"", "gemini_incomplete_response")]
    [InlineData("\"unknown\"", "gemini_incomplete_response")]
    [InlineData("null", "gemini_invalid_response")]
    [InlineData("12", "gemini_invalid_response")]
    [InlineData("{}", "gemini_invalid_response")]
    public async Task Non_stop_or_malformed_finish_reason_never_returns_partial_text(string statusJson, string code)
    {
        const string partial = "partial-output-DO-NOT-RETURN";
        var json = Success.Replace("\"STOP\"", statusJson, StringComparison.Ordinal).Replace("第一段", partial, StringComparison.Ordinal);
        using var factory = CreateFactory((_, _) => Task.FromResult(JsonResponse(json)));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });
        await AssertError(response, HttpStatusCode.BadGateway, code);
        Assert.DoesNotContain(partial, await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(partial, string.Join('\n', factory.Logs.Messages));
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Theory]
    [InlineData("SAFETY")]
    [InlineData("BLOCKLIST")]
    [InlineData("OTHER")]
    public async Task Prompt_blocks_have_a_safe_error_without_a_candidate(string reason)
    {
        using var factory = CreateFactory((_, _) => Task.FromResult(JsonResponse(JsonSerializer.Serialize(new { promptFeedback = new { blockReason = reason } }))));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });
        await AssertError(response, HttpStatusCode.BadGateway, "gemini_prompt_blocked");
        Assert.Equal(1, factory.Handler.Calls);
    }

    [Theory]
    [InlineData(429, 429, "gemini_rate_limited", 2)]
    [InlineData(500, 502, "gemini_upstream_error", 2)]
    [InlineData(503, 502, "gemini_upstream_error", 2)]
    [InlineData(501, 502, "gemini_upstream_error", 1)]
    [InlineData(401, 502, "gemini_upstream_error", 1)]
    [InlineData(302, 502, "gemini_upstream_error", 1)]
    public async Task Upstream_errors_are_bounded_and_never_expose_hostile_error_bodies(
        int upstreamStatus, int expectedStatus, string code, int expectedCalls)
    {
        using var factory = CreateFactory((_, _) => Task.FromResult(JsonResponse(
            JsonSerializer.Serialize(new { error = new { message = FakeKey } }), (HttpStatusCode)upstreamStatus)));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        await AssertError(response, (HttpStatusCode)expectedStatus, code);
        Assert.Equal(expectedCalls, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task A_transient_error_can_recover_on_one_retry(int status)
    {
        var calls = 0;
        using var factory = CreateFactory((_, _) => Task.FromResult(
            Interlocked.Increment(ref calls) == 1
                ? JsonResponse(FakeKey, (HttpStatusCode)status) : JsonResponse(Success)));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Fact]
    public async Task Network_failure_is_safe_and_is_not_retried()
    {
        using var factory = CreateFactory((_, _) => throw new HttpRequestException(FakeKey));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        await AssertError(response, HttpStatusCode.BadGateway, "gemini_unavailable");
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Theory]
    [InlineData("not-json fake-test-key-NEVER-LEAK", "gemini_invalid_response")]
    [InlineData("null", "gemini_invalid_response")]
    [InlineData("{}", "gemini_invalid_response")]
    [InlineData("{\"candidates\":{}}", "gemini_invalid_response")]
    [InlineData("{\"candidates\":[]}", "gemini_empty_response")]
    [InlineData("{\"promptFeedback\":12}", "gemini_invalid_response")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[]}}]}", "gemini_empty_response")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"text\":\"  \"}]}}]}", "gemini_empty_response")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"text\":12}]}}]}", "gemini_invalid_response")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":{}}}]}", "gemini_invalid_response")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"role\":\"user\",\"parts\":[{\"text\":\"wrong role\"}]}}]}", "gemini_invalid_response")]
    [InlineData("{\"modelVersion\":null,\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"text\":\"answer\"}]}}]}", "gemini_invalid_response")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"text\":\"\\uD800\"}]}}]}", "gemini_invalid_response")]
    public async Task Invalid_or_empty_native_output_has_a_safe_error_without_retry(string upstreamBody, string code)
    {
        using var factory = CreateFactory((_, _) => Task.FromResult(JsonResponse(upstreamBody)));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });
        await AssertError(response, HttpStatusCode.BadGateway, code);
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Fact]
    public async Task Client_supplied_key_and_model_cannot_configure_gemini()
    {
        using var factory = CreateFactory((_, _) => throw new InvalidOperationException("Unexpected upstream request"), null, null);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat",
            new { message = "什麼是冪等性？", provider = "gemini", apiKey = FakeKey, model = FakeModel });

        await AssertError(response, HttpStatusCode.ServiceUnavailable, "gemini_not_configured");
        Assert.Equal(0, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unexpected_credential_reflection_in_success_is_rejected(bool inModel)
    {
        var json = inModel ? Success.Replace("actual-model-snapshot", FakeKey, StringComparison.Ordinal)
            : Success.Replace("第二段", FakeKey, StringComparison.Ordinal);
        using var factory = CreateFactory((_, _) => Task.FromResult(JsonResponse(json)));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        await AssertError(response, HttpStatusCode.BadGateway, "gemini_invalid_response");
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Fact]
    public async Task Provider_timeout_is_504_and_cancels_upstream_without_retry()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = CreateFactory(async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            return JsonResponse(Success);
        }, timeout: TimeSpan.FromMilliseconds(50));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        await AssertError(response, HttpStatusCode.GatewayTimeout, "gemini_timeout");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Fact]
    public async Task Timeout_budget_also_bounds_the_retry_delay()
    {
        using var factory = CreateFactory((_, _) => Task.FromResult(JsonResponse(FakeKey, HttpStatusCode.TooManyRequests)),
            timeout: TimeSpan.FromMilliseconds(50));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });

        await AssertError(response, HttpStatusCode.GatewayTimeout, "gemini_timeout");
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_to_upstream_without_retry()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = CreateFactory(async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            return JsonResponse(Success);
        });
        using var client = factory.CreateClient();
        using var cancellation = new CancellationTokenSource();
        var request = client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_gemini_uses_native_google_header_endpoint_and_actual_model(bool includeModelVersion)
    {
        using var factory = CreateFactory(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"https://generativelanguage.googleapis.com/v1beta/models/{FakeModel}:generateContent", request.RequestUri?.AbsoluteUri);
            Assert.Equal(FakeKey, Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Assert.Null(request.Headers.Authorization);
            using var json = JsonDocument.Parse(await (request.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(token));
            Assert.Equal("user", json.RootElement.GetProperty("contents")[0].GetProperty("role").GetString());
            Assert.Equal("什麼是冪等性？", json.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
            Assert.False(json.RootElement.TryGetProperty("tools", out _));
            Assert.Equal(1024, json.RootElement.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
            return JsonResponse(includeModelVersion ? Success : Success.Replace("\"modelVersion\":\"actual-model-snapshot\",", "", StringComparison.Ordinal));
        });
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "gemini" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("第一段第二段第三段", body.RootElement.GetProperty("answer").GetString());
        Assert.Equal("gemini", body.RootElement.GetProperty("provider").GetString());
        Assert.Equal(includeModelVersion ? "actual-model-snapshot" : FakeModel, body.RootElement.GetProperty("model").GetString());
        Assert.False(body.RootElement.GetProperty("isMock").GetBoolean());
        Assert.Equal(1, factory.Handler.Calls);
        AssertSafeLogs(factory);
    }

    private static TestFactory CreateFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        string? key = FakeKey, string? model = FakeModel, TimeSpan? timeout = null) =>
        new(handler, key, model, timeout ?? TimeSpan.FromSeconds(30));

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void AssertSafeLogs(TestFactory factory)
    {
        Assert.DoesNotContain(FakeKey, string.Join('\n', factory.Logs.Messages));
        Assert.DoesNotContain("什麼是冪等性？", string.Join('\n', factory.Logs.Messages));
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeKey, text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("traceId").GetString()));
        Assert.Equal(3, body.RootElement.EnumerateObject().Count());
    }

    private sealed class TestFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        string? key, string? model, TimeSpan timeout) : WebApplicationFactory<Program>
    {
        public FakeHandler Handler { get; } = new(handler);
        public CapturedLogs Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["GEMINI_API_KEY"] = key, ["GEMINI_MODEL"] = model }));
            builder.ConfigureServices(services =>
            {
                ReadyGeminiTestState.Register(services);
                services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
                services.AddHttpClient("Gemini", client => client.Timeout = timeout)
                    .ConfigurePrimaryHttpMessageHandler(() => Handler);
            });
        }
    }

    private sealed class FakeHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return handler(request, token);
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
