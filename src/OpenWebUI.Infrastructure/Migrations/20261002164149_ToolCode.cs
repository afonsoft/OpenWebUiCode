using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ToolCode : Migration
    {
       /// <summary>
       /// Define as alterações aplicadas quando a migration é executada.
       /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Code",
                table: "Tools",
                type: "TEXT",
                nullable: true);
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Code",
                table: "Tools");
        }
    }
}
