using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EnterpriseAI.Infrastructure.Identity.Migrations;

/// <summary>OpenAI 派生向量與本機索引分表；本機重建刪除來源時級聯清除派生快取，不呼叫付費服務。</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261129170000_AddOpenAiKnowledgeEmbeddings")]
public sealed class AddOpenAiKnowledgeEmbeddings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE "OpenAiKnowledgeEmbeddings" (
                "Collection" text NOT NULL,
                "ChunkId" text NOT NULL,
                "Model" text NOT NULL,
                "Embedding" vector(256) NOT NULL,
                PRIMARY KEY ("Collection", "ChunkId", "Model"),
                FOREIGN KEY ("Collection", "ChunkId") REFERENCES "KnowledgeChunks" ("Collection", "ChunkId") ON DELETE CASCADE
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("OpenAiKnowledgeEmbeddings");
    }
}
