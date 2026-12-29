using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ChatRunSteer : Migration
    {
        private static readonly string[] columns = new[] { "RunId", "Status" };

        /// <summary>
        /// Define as alterações aplicadas quando a migration é executada.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChatRunSteers",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    ChatId = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    Mode = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Timestamp = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatRunSteers", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatRunSteers_ChatId",
                table: "ChatRunSteers",
                column: "ChatId");

            migrationBuilder.CreateIndex(
                name: "IX_ChatRunSteers_RunId_Status",
                table: "ChatRunSteers",
                columns: columns);
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatRunSteers");
        }
    }
}
