using EnterpriseAI.Application.Chat;
using EnterpriseAI.Infrastructure.Knowledge;

namespace EnterpriseAI.Infrastructure.AI;

public sealed class GeminiReadinessProbe(HttpClient client, string? key, string? model, string? embeddingModel) : IDisposable
{
    public string? ConfigurationError => string.IsNullOrWhiteSpace(key) ? "gemini_key_missing"
        : !GeminiLlmProvider.IsValidApiKey(key)
            || !GeminiLlmProvider.IsValidModelName(GeminiLlmProvider.ResolveModel(model))
            || (!string.IsNullOrWhiteSpace(embeddingModel) && embeddingModel != GeminiKnowledgeService.DefaultEmbeddingModel)
                ? "gemini_configuration_invalid" : null;

    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        if (ConfigurationError is not null || key is null)
            throw new LlmProviderException("gemini_not_configured", "Gemini 設定無效。", 503);
        // 只送固定合成資料，啟動驗證不讀取資料庫或使用者輸入。
        await new GeminiLlmProvider(client, key, model).GenerateAsync("Reply with OK.", cancellationToken);
        await new GeminiEmbeddingProvider(client, key, GeminiKnowledgeService.DefaultEmbeddingModel)
            .EmbedAsync(["readiness check"], cancellationToken);
    }

    public void Dispose() => client.Dispose();
}
