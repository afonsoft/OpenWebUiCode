using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PrReviewInlineComments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "InlineComments",
                table: "AutomationHooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "InlineMaxPerFile",
                table: "AutomationHooks",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "InlineMaxPerReview",
                table: "AutomationHooks",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InlineComments",
                table: "AutomationHooks");

            migrationBuilder.DropColumn(
                name: "InlineMaxPerFile",
                table: "AutomationHooks");

            migrationBuilder.DropColumn(
                name: "InlineMaxPerReview",
                table: "AutomationHooks");
        }
    }
}
