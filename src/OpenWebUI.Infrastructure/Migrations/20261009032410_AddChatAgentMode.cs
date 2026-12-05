using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenWebUI.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatAgentMode : Migration
    {
       /// <summary>
       /// Define as alterações aplicadas quando a migration é executada.
       /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Mode",
                table: "Chats",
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
                name: "Mode",
                table: "Chats");
        }
    }
}
