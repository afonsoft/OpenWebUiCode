using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AgentPersonas : Migration
    {
        private static readonly string[] PersonaIdChatKeyColumns = new[] {"PersonaId", "ChatKey"};
        private static readonly string[] PersonaIdTimestampColumns = new[] {"PersonaId", "Timestamp"};

        private static readonly string[] columns = new[] { "UserId", "Name" };

        /// <summary>
        /// Define as alterações aplicadas quando a migration é executada.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AgentPersonas",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    SystemPrompt = table.Column<string>(type: "TEXT", nullable: false),
                    ModelId = table.Column<string>(type: "TEXT", nullable: false),
                    GuardrailLevel = table.Column<string>(type: "TEXT", nullable: false),
                    ToolsJson = table.Column<string>(type: "TEXT", nullable: true),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPersonas", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentPersonaSessions",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    PersonaId = table.Column<string>(type: "TEXT", nullable: false),
                    ChatKey = table.Column<string>(type: "TEXT", nullable: false),
                    ChatId = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPersonaSessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentTurns",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    PersonaId = table.Column<string>(type: "TEXT", nullable: false),
                    RunId = table.Column<string>(type: "TEXT", nullable: true),
                    ChatKey = table.Column<string>(type: "TEXT", nullable: false),
                    Channel = table.Column<string>(type: "TEXT", nullable: false),
                    InText = table.Column<string>(type: "TEXT", nullable: false),
                    OutText = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Timestamp = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTurns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentPersonas_UserId_Name",
                table: "AgentPersonas",
                columns: columns,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentPersonaSessions_PersonaId_ChatKey",
                table: "AgentPersonaSessions",
                columns: PersonaIdChatKeyColumns,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTurns_PersonaId_Timestamp",
                table: "AgentTurns",
                columns: PersonaIdTimestampColumns);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTurns_RunId",
                table: "AgentTurns",
                column: "RunId");
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentPersonas");

            migrationBuilder.DropTable(
                name: "AgentPersonaSessions");

            migrationBuilder.DropTable(
                name: "AgentTurns");
        }
    }
}
