using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace EnterpriseAI.Api.Tests;

public sealed class ChatApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient client;

    public ChatApiTests(WebApplicationFactory<Program> factory)
    {
        client = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(ReadyGeminiTestState.Register);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["GEMINI_API_KEY"] = null }));
        }).CreateClient();
    }

    [Fact]
    public async Task Liveness_is_available_without_provider_configuration()
    {
        using var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("healthy", body.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Chat_explains_idempotency_and_identifies_the_actual_mock_provider()
    {
        using var response = await client.PostAsJsonAsync("/api/chat", new { message = "什麼是冪等性？", provider = "mock" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var chat = body.RootElement;
        Assert.Contains("重複執行", chat.GetProperty("answer").GetString());
        Assert.Contains("相同", chat.GetProperty("answer").GetString());
        Assert.Equal("mock", chat.GetProperty("provider").GetString());
        Assert.Equal("mock-v1", chat.GetProperty("model").GetString());
        Assert.True(chat.GetProperty("isMock").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(chat.GetProperty("requestId").GetString()));
        Assert.Equal("general", chat.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, chat.GetProperty("conversationId").ValueKind);
        Assert.Empty(chat.GetProperty("sources").EnumerateArray());
        Assert.Empty(chat.GetProperty("toolExecutions").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, chat.GetProperty("usage").ValueKind);
    }

    [Fact]
    public async Task Other_questions_receive_a_deterministic_mock_answer_without_claiming_model_knowledge()
    {
        const string message = "今天天氣如何？";
        using var firstResponse = await client.PostAsJsonAsync("/api/chat", new { message, provider = "mock" });
        using var secondResponse = await client.PostAsJsonAsync("/api/chat", new { message, provider = "mock" });
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        using var first = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        using var second = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync());

        var answer = first.RootElement.GetProperty("answer").GetString();
        Assert.Contains("Mock", answer);
        Assert.Contains(message, answer);
        Assert.Contains("未呼叫外部模型", answer);
        Assert.Equal(answer, second.RootElement.GetProperty("answer").GetString());
        Assert.NotEqual(first.RootElement.GetProperty("requestId").GetString(),
            second.RootElement.GetProperty("requestId").GetString());
    }

    public static TheoryData<string> InvalidRequests => new()
    {
        "{}",
        "null",
        "{\"message\":null}",
        "{\"message\":\"\"}",
        "{\"message\":\" \\t\\n\"}",
        "{\"message\":12}",
        "{\"message\":",
        JsonSerializer.Serialize(new { message = new string('問', 2001) }),
        JsonSerializer.Serialize(new { message = new string(' ', 2000) + "問" }),
        JsonSerializer.Serialize(new { message = string.Concat(Enumerable.Repeat("😀", 1000)) + "問" })
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task Invalid_messages_have_a_safe_consistent_error(string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/chat", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = body.RootElement;
        Assert.Equal("invalid_message", error.GetProperty("code").GetString());
        Assert.Equal("訊息不可空白，且長度不得超過 2000 個 UTF-16 字元。", error.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("traceId").GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exactly_2000_utf16_units_are_accepted(bool useSurrogatePairs)
    {
        var message = useSurrogatePairs
            ? string.Concat(Enumerable.Repeat("😀", 1000))
            : new string('問', 2000);
        Assert.Equal(2000, message.Length);

        using var response = await client.PostAsJsonAsync("/api/chat", new { message, provider = "mock" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Openapi_describes_chat_success_validation_and_input_limit()
    {
        using var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var document = body.RootElement;
        var chat = document.GetProperty("paths").GetProperty("/api/chat").GetProperty("post");
        Assert.True(chat.GetProperty("responses").TryGetProperty("200", out _));
        Assert.True(chat.GetProperty("responses").TryGetProperty("400", out _));
        Assert.Equal(2000, document.GetProperty("components").GetProperty("schemas")
            .GetProperty("ChatRequest").GetProperty("properties").GetProperty("message")
            .GetProperty("maxLength").GetInt32());
    }
}
