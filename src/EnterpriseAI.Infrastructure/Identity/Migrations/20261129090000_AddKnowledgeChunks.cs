using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EnterpriseAI.Infrastructure.Identity.Migrations;

/// <summary>固定 Demo 索引由參數化 SQL 管理，與 Identity 的 EF 模型分離。</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261129090000_AddKnowledgeChunks")]
public sealed class AddKnowledgeChunks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE "KnowledgeChunks" (
                "Collection" text NOT NULL,
                "DocumentId" text NOT NULL,
                "Title" text NOT NULL,
                "Version" text NOT NULL,
                "Section" text NOT NULL,
                "ChunkId" text NOT NULL,
                "Excerpt" text NOT NULL,
                "Embedding" vector(6) NOT NULL,
                PRIMARY KEY ("Collection", "ChunkId"),
                UNIQUE ("Collection", "DocumentId", "Version", "Section")
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Extension 可能由其他資料使用；僅移除此 migration 自己建立的表。
        migrationBuilder.DropTable("KnowledgeChunks");
    }
}
