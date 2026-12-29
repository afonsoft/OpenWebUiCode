using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SecretAccessAuditsAndVaultHardening : Migration
    {
        private static readonly string[] columns = new[] { "UserId", "CreatedAt" };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SecretAccessAudits",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: true),
                    Level = table.Column<string>(type: "TEXT", nullable: false),
                    Action = table.Column<string>(type: "TEXT", nullable: false),
                    Surface = table.Column<string>(type: "TEXT", nullable: true),
                    Count = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SecretAccessAudits", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SecretAccessAudits_CreatedAt",
                table: "SecretAccessAudits",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_SecretAccessAudits_UserId_CreatedAt",
                table: "SecretAccessAudits",
                columns: columns);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SecretAccessAudits");
        }
    }
}
