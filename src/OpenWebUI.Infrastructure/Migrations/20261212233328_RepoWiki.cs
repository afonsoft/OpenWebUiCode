using Microsoft.EntityFrameworkCore.Migrations;
using IndexColumns = OpenWebUI.Infrastructure.Data.MigrationIndexColumns.RepoWiki;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RepoWiki : Migration
    {

        private static readonly string[] columns = new[] { "Status", "UpdatedAt" };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RepoWikiBootstraps",
                columns: table => new
                {
                    RepoSlug = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: true),
                    RequestedByUserId = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    LastAttemptAt = table.Column<long>(type: "INTEGER", nullable: true),
                    LastSuccessAt = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepoWikiBootstraps", x => x.RepoSlug);
                });

            migrationBuilder.CreateTable(
                name: "RepoWikiPages",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    RepoSlug = table.Column<string>(type: "TEXT", nullable: false),
                    Slug = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Summary = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "TEXT", nullable: true),
                    ApprovedByUserId = table.Column<string>(type: "TEXT", nullable: true),
                    ContentHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    PublishedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepoWikiPages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RepoWikiSuggestions",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    RepoSlug = table.Column<string>(type: "TEXT", nullable: false),
                    PageId = table.Column<string>(type: "TEXT", nullable: true),
                    Slug = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    ProposedSummary = table.Column<string>(type: "TEXT", nullable: false),
                    ProposedContent = table.Column<string>(type: "TEXT", nullable: false),
                    Rationale = table.Column<string>(type: "TEXT", nullable: false),
                    SourcesJson = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    ProposedByUserId = table.Column<string>(type: "TEXT", nullable: true),
                    ReviewedByUserId = table.Column<string>(type: "TEXT", nullable: true),
                    ReviewNote = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    ReviewedAt = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepoWikiSuggestions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RepoWikiBootstraps_Status_UpdatedAt",
                table: "RepoWikiBootstraps",
                columns: columns);

            migrationBuilder.CreateIndex(
                name: "IX_RepoWikiPages_RepoSlug_Slug",
                table: "RepoWikiPages",
                columns: IndexColumns.RepoSlugSlugColumns,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepoWikiPages_RepoSlug_UpdatedAt",
                table: "RepoWikiPages",
                columns: IndexColumns.RepoSlugUpdatedAtColumns);

            migrationBuilder.CreateIndex(
                name: "IX_RepoWikiSuggestions_RepoSlug_Slug_Status",
                table: "RepoWikiSuggestions",
                columns: IndexColumns.RepoSlugSlugStatusColumns);

            migrationBuilder.CreateIndex(
                name: "IX_RepoWikiSuggestions_Status_CreatedAt",
                table: "RepoWikiSuggestions",
                columns: IndexColumns.StatusCreatedAtColumns);

            // RepoSlug passa a ser normalizado lowercase em memórias novas;
            // alinha linhas antigas para que o escopo continue casando.
            migrationBuilder.Sql(
                "UPDATE \"AgentMemories\" SET \"RepoSlug\" = lower(\"RepoSlug\") WHERE \"RepoSlug\" IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RepoWikiBootstraps");

            migrationBuilder.DropTable(
                name: "RepoWikiPages");

            migrationBuilder.DropTable(
                name: "RepoWikiSuggestions");
        }
    }
}
