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
            // Não há como restaurar o plaintext real a partir do vault protegido.
            // Antes de remover a referência, hooks migrados recebem um segredo
            // aleatório desconhecido: o runtime anterior continua exigindo
            // assinatura e falha fechado em vez de aceitar webhook unsigned.
            migrationBuilder.Sql("""
                UPDATE "AutomationHooks"
                SET "Secret" = lower(hex(randomblob(32)))
                WHERE "SecretRef" IS NOT NULL
                  AND ("Secret" IS NULL OR length("Secret") = 0)
                """);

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
