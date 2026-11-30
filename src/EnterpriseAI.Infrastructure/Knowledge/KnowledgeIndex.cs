using System.Security.Cryptography;
using System.Text;
using EnterpriseAI.Application.Knowledge;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EnterpriseAI.Infrastructure.Knowledge;

public sealed class KnowledgeIndex(IdentityDbContext db, IEmbeddingProvider embeddings)
{
    public const string Collection = "demo-common-v1";
    private const string ManagerCollection = "demo-manager-v1";
    private const string Version = "2026-11-01";
    // Mock 與 Gemini 共用固定文件白名單；條件必須在外送與排序前套用。
    internal const string ReadableDocumentsSql = """
        (("Collection" = @commonCollection AND "DocumentId" IN ('travel-policy', 'security-policy'))
            OR (@canReadManagerDocument AND "Collection" = @managerCollection AND "DocumentId" = 'manager-policy'))
            AND "Version" = @version
        """;

    internal static void AddScopeParameters(NpgsqlCommand command, bool canReadManagerDocument)
    {
        command.Parameters.AddWithValue("commonCollection", Collection);
        command.Parameters.AddWithValue("managerCollection", ManagerCollection);
        command.Parameters.AddWithValue("canReadManagerDocument", canReadManagerDocument);
        command.Parameters.AddWithValue("version", Version);
    }

    /// <summary>原子取代共同與主管 Demo 集合；不修改帳號、角色或簽核資料。</summary>
    public async Task RebuildAsync(CancellationToken cancellationToken)
    {
        var chunks = new List<(string Collection, KnowledgeSource Source)>();
        foreach (var (collection, id, title) in new[]
        {
            (Collection, "travel-policy", "出差管理辦法"),
            (Collection, "security-policy", "資訊安全規範"),
            (ManagerCollection, "manager-policy", "主管專用人事規定")
        })
        {
            var documentStart = chunks.Count;
            await using var stream = typeof(KnowledgeIndex).Assembly.GetManifestResourceStream(
                $"EnterpriseAI.Infrastructure.Knowledge.Documents.{title}.md")
                ?? throw new InvalidOperationException("The fixed demo knowledge document is missing.");
            using var reader = new StreamReader(stream);
            var markdown = await reader.ReadToEndAsync(cancellationToken);
            foreach (var part in markdown.Split("\n## ").Skip(1))
            {
                var lines = part.Split('\n', 2);
                if (lines.Length != 2 || string.IsNullOrWhiteSpace(lines[0]) || string.IsNullOrWhiteSpace(lines[1]))
                    throw new InvalidOperationException("The fixed demo knowledge section is empty.");
                var section = lines[0].Trim();
                var excerpt = lines[1].Trim();
                var chunkId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{collection}/{id}/{Version}/{section}/{excerpt}")));
                chunks.Add((collection, new KnowledgeSource(id, title, Version, section, chunkId, excerpt)));
            }
            if (chunks.Count == documentStart)
                throw new InvalidOperationException("The fixed demo knowledge document has no sections.");
        }

        // 全部解析與向量完成後才開交易；重建失敗或取消時保留上一次完整索引。
        var vectors = new List<float[]>();
        foreach (var chunk in chunks)
            vectors.Add(await embeddings.EmbedAsync(chunk.Source.Excerpt, cancellationToken));
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("", connection, transaction);
            command.CommandText = "SELECT pg_advisory_xact_lock(580505);";
            await command.ExecuteNonQueryAsync(cancellationToken);
            command.CommandText = "DELETE FROM \"KnowledgeChunks\" WHERE \"Collection\" IN (@commonCollection, @managerCollection);";
            command.Parameters.AddWithValue("commonCollection", Collection);
            command.Parameters.AddWithValue("managerCollection", ManagerCollection);
            await command.ExecuteNonQueryAsync(cancellationToken);

            // 僅取代本票固定集合，單次批次寫入不接觸 Identity 或簽核資料。
            var rows = new List<string>();
            for (var index = 0; index < chunks.Count; index++)
            {
                var (collection, chunk) = chunks[index];
                rows.Add($"(@collection{index}, @id{index}, @title{index}, @version{index}, @section{index}, @chunk{index}, @excerpt{index}, @embedding{index}::vector)");
                command.Parameters.AddWithValue($"collection{index}", collection);
                command.Parameters.AddWithValue($"id{index}", chunk.DocumentId);
                command.Parameters.AddWithValue($"title{index}", chunk.Title);
                command.Parameters.AddWithValue($"version{index}", chunk.Version);
                command.Parameters.AddWithValue($"section{index}", chunk.Section);
                command.Parameters.AddWithValue($"chunk{index}", chunk.ChunkId);
                command.Parameters.AddWithValue($"excerpt{index}", chunk.Excerpt);
                command.Parameters.AddWithValue($"embedding{index}", vectors[index]);
            }
            command.CommandText = "INSERT INTO \"KnowledgeChunks\" (\"Collection\", \"DocumentId\", \"Title\", \"Version\", \"Section\", \"ChunkId\", \"Excerpt\", \"Embedding\") VALUES "
                + string.Join(", ", rows);
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>依伺服器確認的權限先限制固定文件，再排序並取單一原始章節；沒有依據時傳回空陣列。</summary>
    public async Task<KnowledgeSource[]> SearchAsync(string question, bool canReadManagerDocument, CancellationToken cancellationToken)
    {
        var vector = await embeddings.EmbedAsync(question, cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await using var command = new NpgsqlCommand($"""
                SELECT "DocumentId", "Title", "Version", "Section", "ChunkId", "Excerpt"
                FROM "KnowledgeChunks"
                WHERE {ReadableDocumentsSql} AND 1 - ("Embedding" <=> @embedding::vector) >= 0.75
                ORDER BY "Embedding" <=> @embedding::vector, "ChunkId"
                LIMIT 1
                """, connection);
            AddScopeParameters(command, canReadManagerDocument);
            command.Parameters.AddWithValue("embedding", vector);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? [new KnowledgeSource(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetString(5))]
                : [];
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
