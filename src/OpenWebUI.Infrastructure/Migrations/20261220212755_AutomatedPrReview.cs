using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AutomatedPrReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LabelsJson",
                table: "AutomationHooks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModelId",
                table: "AutomationHooks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Pipeline",
                table: "AutomationHooks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayloadMetaJson",
                table: "AutomationHookDeliveries",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LabelsJson",
                table: "AutomationHooks");

            migrationBuilder.DropColumn(
                name: "ModelId",
                table: "AutomationHooks");

            migrationBuilder.DropColumn(
                name: "Pipeline",
                table: "AutomationHooks");

            migrationBuilder.DropColumn(
                name: "PayloadMetaJson",
                table: "AutomationHookDeliveries");
        }
    }
}
