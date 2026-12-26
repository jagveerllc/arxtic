using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arxtic.Infrastructure.Migrations.Retrieval
{
    /// <summary>Embeddings in one byte a value. The old ones aren't converted: each source is embedded again at its next use.</summary>
    public partial class PackedEmbeddings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM source_chunks; DELETE FROM snapshot_embeddings;");
            migrationBuilder.DropColumn(name: "embedding", table: "source_chunks");
            migrationBuilder.AddColumn<byte[]>(name: "embedding", table: "source_chunks", type: "bytea", nullable: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM source_chunks; DELETE FROM snapshot_embeddings;");
            migrationBuilder.DropColumn(name: "embedding", table: "source_chunks");
            migrationBuilder.AddColumn<float[]>(name: "embedding", table: "source_chunks", type: "real[]", nullable: false);
        }
    }
}
