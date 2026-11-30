using EnterpriseAI.Application.Chat;
using EnterpriseAI.Application.Knowledge;
using EnterpriseAI.Infrastructure.AI;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EnterpriseAI.Infrastructure.Knowledge;

public sealed class GeminiKnowledgeService(IdentityDbContext db, HttpClient client,
    string? apiKey, string? responseModel, string? embeddingModel)
{
    public const string DefaultEmbeddingModel = "gemini-embedding-2";
    private const string NoEvidence = "依目前可用資料無法確認。";

    /// <summary>外送本次有權讀取的片段；完整驗證批次後才寫入派生向量，回答僅使用本次取回的來源。</summary>
    public async Task<(ChatAnswer Answer, KnowledgeSource[] Sources)> SendAsync(string question, bool canReadManagerDocument,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = apiKey;
        var answerModel = GeminiLlmProvider.ResolveModel(responseModel);
        var vectorModel = string.IsNullOrWhiteSpace(embeddingModel) ? DefaultEmbeddingModel : embeddingModel;
        if (string.IsNullOrWhiteSpace(key) || !GeminiLlmProvider.IsValidApiKey(key)
            || !GeminiLlmProvider.IsValidModelName(answerModel) || vectorModel != DefaultEmbeddingModel)
            throw new LlmProviderException("gemini_not_configured", "後端尚未設定有效的 Gemini 金鑰或模型。", 503);

        var missing = await ReadMissingAsync(vectorModel, canReadManagerDocument, cancellationToken);
        var inputs = missing.Select(chunk => $"title: {chunk.Title} | text: {chunk.Excerpt}").Append($"task: question answering | query: {question}").ToArray();
        var vectors = await new GeminiEmbeddingProvider(client, key, vectorModel).EmbedAsync(inputs, cancellationToken);
        var sources = await PersistAndSearchAsync(missing, vectors, vectorModel, canReadManagerDocument, cancellationToken);
        if (sources.Length == 0)
            return (new ChatAnswer(NoEvidence, "gemini", vectorModel, false), []);
        var result = await new GeminiLlmProvider(client, key, answerModel).GenerateKnowledgeAsync(question, sources, cancellationToken);
        if (!result.HasEvidence)
            return (result.Answer with { Answer = NoEvidence }, []);
        return (result.Answer, sources);
    }

    private async Task<List<(string Collection, string ChunkId, string Title, string Excerpt)>> ReadMissingAsync(string model,
        bool canReadManagerDocument, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand($"""
                SELECT c."Collection", c."ChunkId", c."Title", c."Excerpt"
                FROM (SELECT * FROM "KnowledgeChunks" WHERE {KnowledgeIndex.ReadableDocumentsSql}) c
                WHERE NOT EXISTS (SELECT 1 FROM "GeminiKnowledgeEmbeddings" e
                    WHERE e."Collection" = c."Collection" AND e."ChunkId" = c."ChunkId" AND e."Model" = @model)
                ORDER BY c."Collection", c."ChunkId"
                """, (NpgsqlConnection)db.Database.GetDbConnection());
            KnowledgeIndex.AddScopeParameters(command, canReadManagerDocument);
            command.Parameters.AddWithValue("model", model);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var missing = new List<(string Collection, string ChunkId, string Title, string Excerpt)>();
            while (await reader.ReadAsync(cancellationToken))
                missing.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            return missing;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<KnowledgeSource[]> PersistAndSearchAsync(List<(string Collection, string ChunkId, string Title, string Excerpt)> missing,
        float[][] vectors, string model, bool canReadManagerDocument, CancellationToken cancellationToken)
    {
        // 網路呼叫已完成且整批向量通過驗證，短交易只負責原子寫入與同模型的檢索。
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            if (missing.Count > 0)
            {
                await using var insert = new NpgsqlCommand("", connection, transaction);
                insert.Parameters.AddWithValue("model", model);
                var rows = new List<string>();
                for (var index = 0; index < missing.Count; index++)
                {
                    rows.Add($"(@collection{index}, @chunk{index}, @model, @vector{index}::vector)");
                    insert.Parameters.AddWithValue($"collection{index}", missing[index].Collection);
                    insert.Parameters.AddWithValue($"chunk{index}", missing[index].ChunkId);
                    insert.Parameters.AddWithValue($"vector{index}", vectors[index]);
                }
                insert.CommandText = "INSERT INTO \"GeminiKnowledgeEmbeddings\" (\"Collection\", \"ChunkId\", \"Model\", \"Embedding\") VALUES "
                    + string.Join(", ", rows) + " ON CONFLICT (\"Collection\", \"ChunkId\", \"Model\") DO UPDATE SET \"Embedding\" = EXCLUDED.\"Embedding\"";
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var command = new NpgsqlCommand($"""
                SELECT c."DocumentId", c."Title", c."Version", c."Section", c."ChunkId", c."Excerpt"
                FROM (SELECT * FROM "KnowledgeChunks" WHERE {KnowledgeIndex.ReadableDocumentsSql}) c
                JOIN "GeminiKnowledgeEmbeddings" e ON e."Collection" = c."Collection" AND e."ChunkId" = c."ChunkId" AND e."Model" = @model
                WHERE 1 - (e."Embedding" <=> @embedding::vector) >= 0.75
                ORDER BY e."Embedding" <=> @embedding::vector, c."ChunkId" LIMIT 1
                """, connection, transaction);
            KnowledgeIndex.AddScopeParameters(command, canReadManagerDocument);
            command.Parameters.AddWithValue("model", model);
            command.Parameters.AddWithValue("embedding", vectors[^1]);
            KnowledgeSource[] sources;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                sources = await reader.ReadAsync(cancellationToken)
                    ? [new KnowledgeSource(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetString(4), reader.GetString(5))]
                    : [];
            }
            await transaction.CommitAsync(cancellationToken);
            return sources;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
