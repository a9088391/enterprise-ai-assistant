namespace EnterpriseAI.Api.Setup;

internal sealed class GeminiSettings(string? apiKey, string? model, string? embeddingModel)
{
    public string? ApiKey { get; } = apiKey;
    public string? Model { get; } = model;
    public string? EmbeddingModel { get; } = embeddingModel;
}
