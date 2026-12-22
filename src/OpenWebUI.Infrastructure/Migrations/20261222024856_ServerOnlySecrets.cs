using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ServerOnlySecrets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Consumer",
                table: "SecretAccessAudits",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Result",
                table: "SecretAccessAudits",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SecretRef",
                table: "SecretAccessAudits",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SecretRef",
                table: "AutomationHooks",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Consumer",
                table: "SecretAccessAudits");

            migrationBuilder.DropColumn(
                name: "Result",
                table: "SecretAccessAudits");

            migrationBuilder.DropColumn(
                name: "SecretRef",
                table: "SecretAccessAudits");

            migrationBuilder.DropColumn(
                name: "SecretRef",
                table: "AutomationHooks");
        }
    }
}
