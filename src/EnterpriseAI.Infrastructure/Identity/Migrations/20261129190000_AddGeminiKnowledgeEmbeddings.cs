using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EnterpriseAI.Infrastructure.Identity.Migrations;

/// <summary>獨立保存 Gemini 768 維派生向量；舊 migration、索引與使用者資料不變。</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261129190000_AddGeminiKnowledgeEmbeddings")]
public sealed class AddGeminiKnowledgeEmbeddings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE "GeminiKnowledgeEmbeddings" (
                "Collection" text NOT NULL,
                "ChunkId" text NOT NULL,
                "Model" text NOT NULL,
                "Embedding" vector(768) NOT NULL,
                PRIMARY KEY ("Collection", "ChunkId", "Model"),
                FOREIGN KEY ("Collection", "ChunkId") REFERENCES "KnowledgeChunks" ("Collection", "ChunkId") ON DELETE CASCADE
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("GeminiKnowledgeEmbeddings");
    }
}
