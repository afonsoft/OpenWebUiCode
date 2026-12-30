using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RunArtifacts : Migration
    {
        private static readonly string[] ChatIdArtifactKeyVersionColumns = new[] {"ChatId", "ArtifactKey", "Version"};
        private static readonly string[] UserIdChatIdRunIdUpdatedAtColumns = new[] {"UserId", "ChatId", "RunId", "UpdatedAt"};

        private static readonly string[] columns = new[] { "ArtifactId", "CreatedAt" };

        /// <summary>
        /// Define as alterações aplicadas quando a migration é executada.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RunArtifacts",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    ChatId = table.Column<string>(type: "TEXT", nullable: false),
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    ArtifactKey = table.Column<string>(type: "TEXT", nullable: false),
                    Type = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    ContentRef = table.Column<string>(type: "TEXT", nullable: true),
                    Content = table.Column<string>(type: "TEXT", nullable: true),
                    Summary = table.Column<string>(type: "TEXT", nullable: true),
                    MetadataJson = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewedByUserId = table.Column<string>(type: "TEXT", nullable: true),
                    ReviewedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunArtifacts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunArtifacts_Chats_ChatId",
                        column: x => x.ChatId,
                        principalTable: "Chats",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RunArtifactComments",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    ArtifactId = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunArtifactComments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunArtifactComments_RunArtifacts_ArtifactId",
                        column: x => x.ArtifactId,
                        principalTable: "RunArtifacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RunArtifactComments_ArtifactId_CreatedAt",
                table: "RunArtifactComments",
                columns: columns);

            migrationBuilder.CreateIndex(
                name: "IX_RunArtifacts_ChatId_ArtifactKey_Version",
                table: "RunArtifacts",
                columns: ChatIdArtifactKeyVersionColumns);

            migrationBuilder.CreateIndex(
                name: "IX_RunArtifacts_UserId_ChatId_RunId_UpdatedAt",
                table: "RunArtifacts",
                columns: UserIdChatIdRunIdUpdatedAtColumns);
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RunArtifactComments");

            migrationBuilder.DropTable(
                name: "RunArtifacts");
        }
    }
}
