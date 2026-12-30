using Microsoft.EntityFrameworkCore.Migrations;
using IndexColumns = OpenWebUI.Infrastructure.Data.MigrationIndexColumns.AddChatTaskLists;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatTaskLists : Migration
    {

        private static readonly string[] columns = new[] { "ChatId", "RunId", "Seq" };

        /// <summary>
        /// Define as alterações aplicadas quando a migration é executada.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChatTaskLists",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    ChatId = table.Column<string>(type: "TEXT", nullable: false),
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    Workdir = table.Column<string>(type: "TEXT", nullable: false),
                    Seq = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemsJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatTaskLists", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatTaskLists_ChatId_RunId_Seq",
                table: "ChatTaskLists",
                columns: columns);

            migrationBuilder.CreateIndex(
                name: "IX_ChatTaskLists_Workdir_CreatedAt",
                table: "ChatTaskLists",
                columns: IndexColumns.WorkdirCreatedAtColumns);
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatTaskLists");
        }
    }
}
