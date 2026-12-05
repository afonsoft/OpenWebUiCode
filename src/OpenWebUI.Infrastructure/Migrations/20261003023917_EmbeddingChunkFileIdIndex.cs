using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class EmbeddingChunkFileIdIndex : Migration
    {
       /// <summary>
       /// Define as alterações aplicadas quando a migration é executada.
       /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_EmbeddingChunks_FileId",
                table: "EmbeddingChunks",
                column: "FileId");
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EmbeddingChunks_FileId",
                table: "EmbeddingChunks");
        }
    }
}
