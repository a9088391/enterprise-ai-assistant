namespace EnterpriseAI.Application.Knowledge;

/// <summary>本機知識索引與問題使用相同版本的向量產生規則。</summary>
public interface IEmbeddingProvider
{
    Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken);
}
