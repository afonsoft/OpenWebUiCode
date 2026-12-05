using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AutomationSchedulerAdvanced : Migration
    {
       /// <summary>
       /// Define as alterações aplicadas quando a migration é executada.
       /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ApprovalPreset",
                table: "Automations",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "CronExpression",
                table: "Automations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TimeZoneId",
                table: "Automations",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "RunId",
                table: "AutomationRuns",
                type: "TEXT",
                nullable: true);
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApprovalPreset",
                table: "Automations");

            migrationBuilder.DropColumn(
                name: "CronExpression",
                table: "Automations");

            migrationBuilder.DropColumn(
                name: "TimeZoneId",
                table: "Automations");

            migrationBuilder.DropColumn(
                name: "RunId",
                table: "AutomationRuns");
        }
    }
}
