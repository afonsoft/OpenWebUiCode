using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class KnowledgeNoteRepoSlug : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RepoSlug",
                table: "KnowledgeNotes",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeNotes_UserId_RepoSlug",
                table: "KnowledgeNotes",
                columns: new[] { "UserId", "RepoSlug" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_KnowledgeNotes_UserId_RepoSlug",
                table: "KnowledgeNotes");

            migrationBuilder.DropColumn(
                name: "RepoSlug",
                table: "KnowledgeNotes");
        }
    }
}
