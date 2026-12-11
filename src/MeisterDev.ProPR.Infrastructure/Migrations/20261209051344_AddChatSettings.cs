using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "chat_policy",
                table: "tenants",
                type: "text",
                nullable: false,
                defaultValue: "installation_default");

            migrationBuilder.AddColumn<int>(
                name: "chat_retention_days",
                table: "tenants",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "chat_use_allowed",
                table: "ai_connection_profiles",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "client_ai_model_uses",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    configured_model_id = table.Column<Guid>(type: "uuid", nullable: false),
                    use = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    is_default = table.Column<bool>(type: "boolean", nullable: false),
                    reasoning_level = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_ai_model_uses", x => x.id);
                    table.CheckConstraint("ck_client_ai_model_uses_use", "use IN ('chat', 'fix')");
                    table.ForeignKey(
                        name: "FK_client_ai_model_uses_ai_configured_models_configured_model_~",
                        column: x => x.configured_model_id,
                        principalTable: "ai_configured_models",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_client_ai_model_uses_ai_connection_profiles_connection_id",
                        column: x => x.connection_id,
                        principalTable: "ai_connection_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_client_ai_model_uses_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "client_chat_scope_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    scm_scope_id = table.Column<Guid>(type: "uuid", nullable: true),
                    procursor_source_id = table.Column<Guid>(type: "uuid", nullable: true),
                    provider_scope_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    provider_project_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    repository_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    display_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_chat_scope_entries", x => x.id);
                    table.CheckConstraint("ck_client_chat_scope_entries_kind", "(kind = 'scm_scope' AND scm_scope_id IS NOT NULL AND procursor_source_id IS NULL AND repository_id IS NULL) OR (kind = 'repository' AND scm_scope_id IS NOT NULL AND procursor_source_id IS NULL AND provider_scope_path IS NOT NULL AND provider_project_key IS NOT NULL AND repository_id IS NOT NULL AND display_path IS NOT NULL) OR (kind = 'procursor_source' AND procursor_source_id IS NOT NULL AND scm_scope_id IS NULL AND repository_id IS NULL)");
                    table.ForeignKey(
                        name: "FK_client_chat_scope_entries_client_scm_scopes_scm_scope_id",
                        column: x => x.scm_scope_id,
                        principalTable: "client_scm_scopes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_client_chat_scope_entries_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_client_chat_scope_entries_procursor_knowledge_sources_procu~",
                        column: x => x.procursor_source_id,
                        principalTable: "procursor_knowledge_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "client_chat_settings",
                columns: table => new
                {
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scm_scope_mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    procursor_source_mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_chat_settings", x => x.client_id);
                    table.CheckConstraint("ck_client_chat_settings_procursor_source_mode", "procursor_source_mode IN ('all', 'selected', 'none')");
                    table.CheckConstraint("ck_client_chat_settings_scm_scope_mode", "scm_scope_mode IN ('all', 'selected')");
                    table.ForeignKey(
                        name: "FK_client_chat_settings_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_client_ai_model_uses_configured_model_id",
                table: "client_ai_model_uses",
                column: "configured_model_id");

            migrationBuilder.CreateIndex(
                name: "ix_client_ai_model_uses_connection_id",
                table: "client_ai_model_uses",
                column: "connection_id");

            migrationBuilder.CreateIndex(
                name: "ux_client_ai_model_uses_default",
                table: "client_ai_model_uses",
                columns: new[] { "client_id", "use" },
                unique: true,
                filter: "is_default");

            migrationBuilder.CreateIndex(
                name: "ux_client_ai_model_uses_model",
                table: "client_ai_model_uses",
                columns: new[] { "client_id", "configured_model_id", "use" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_client_chat_scope_entries_procursor_source_id",
                table: "client_chat_scope_entries",
                column: "procursor_source_id");

            migrationBuilder.CreateIndex(
                name: "ix_client_chat_scope_entries_scm_scope_id",
                table: "client_chat_scope_entries",
                column: "scm_scope_id");

            migrationBuilder.CreateIndex(
                name: "ux_client_chat_scope_entries_procursor_source",
                table: "client_chat_scope_entries",
                columns: new[] { "client_id", "procursor_source_id" },
                unique: true,
                filter: "kind = 'procursor_source'");

            migrationBuilder.CreateIndex(
                name: "ux_client_chat_scope_entries_repository",
                table: "client_chat_scope_entries",
                columns: new[] { "client_id", "scm_scope_id", "provider_scope_path", "provider_project_key", "repository_id" },
                unique: true,
                filter: "kind = 'repository'");

            migrationBuilder.CreateIndex(
                name: "ux_client_chat_scope_entries_scm_scope",
                table: "client_chat_scope_entries",
                columns: new[] { "client_id", "scm_scope_id" },
                unique: true,
                filter: "kind = 'scm_scope'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "client_ai_model_uses");

            migrationBuilder.DropTable(
                name: "client_chat_scope_entries");

            migrationBuilder.DropTable(
                name: "client_chat_settings");

            migrationBuilder.DropColumn(
                name: "chat_policy",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "chat_retention_days",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "chat_use_allowed",
                table: "ai_connection_profiles");
        }
    }
}
