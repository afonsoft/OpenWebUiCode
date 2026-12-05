using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class UserManagement : Migration
    {
       /// <summary>
       /// Define as alterações aplicadas quando a migration é executada.
       /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "LastActiveAt",
                table: "Users",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PermissionsJson",
                table: "Users",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

       /// <summary>
       /// Define as alterações executadas para reverter a migration.
       /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastActiveAt",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "PermissionsJson",
                table: "Users");
        }
    }
}
