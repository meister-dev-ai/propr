using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAiDefinitionsToChatTurns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_client_ai_definition_exclusions_ai_definitions_definition_id",
                table: "client_ai_definition_exclusions");

            migrationBuilder.AddColumn<string>(
                name: "definitions_json",
                table: "chat_turns",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "agent_id",
                table: "chat_conversations",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "definitions_json",
                table: "chat_turns");

            migrationBuilder.DropColumn(
                name: "agent_id",
                table: "chat_conversations");

            // A skill of ProPR has no row in ai_definitions, so its exclusions would violate the foreign key.
            migrationBuilder.Sql(
                "DELETE FROM client_ai_definition_exclusions AS e WHERE NOT EXISTS (SELECT 1 FROM ai_definitions AS d WHERE d.id = e.definition_id);");

            migrationBuilder.AddForeignKey(
                name: "FK_client_ai_definition_exclusions_ai_definitions_definition_id",
                table: "client_ai_definition_exclusions",
                column: "definition_id",
                principalTable: "ai_definitions",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
