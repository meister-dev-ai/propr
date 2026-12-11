using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatConversations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "chat_conversations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    pull_request_provider = table.Column<int>(type: "integer", nullable: true),
                    pull_request_host_base_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    pull_request_repository_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    pull_request_number = table.Column<int>(type: "integer", nullable: true),
                    title_protected = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_message_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    message_count = table.Column<int>(type: "integer", nullable: false),
                    content_chars = table.Column<long>(type: "bigint", nullable: false),
                    input_tokens = table.Column<long>(type: "bigint", nullable: false),
                    output_tokens = table.Column<long>(type: "bigint", nullable: false),
                    estimated_cost_usd = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: true),
                    configured_model_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_conversations", x => x.id);
                    table.CheckConstraint("ck_chat_conversations_kind", "kind IN ('general', 'pull_request')");
                    table.CheckConstraint("ck_chat_conversations_pull_request", "(kind = 'general' AND pull_request_provider IS NULL AND pull_request_host_base_url IS NULL AND pull_request_repository_id IS NULL AND pull_request_number IS NULL) OR (kind = 'pull_request' AND pull_request_provider IS NOT NULL AND pull_request_host_base_url IS NOT NULL AND pull_request_repository_id IS NOT NULL AND pull_request_number IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_chat_conversations_app_users_user_id",
                        column: x => x.user_id,
                        principalTable: "app_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_chat_conversations_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_chat_conversations_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "chat_messages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<int>(type: "integer", nullable: false),
                    turn_id = table.Column<Guid>(type: "uuid", nullable: true),
                    role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    content_protected = table.Column<string>(type: "text", nullable: false),
                    content_chars = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: true),
                    configured_model_id = table.Column<Guid>(type: "uuid", nullable: true),
                    input_tokens = table.Column<long>(type: "bigint", nullable: true),
                    output_tokens = table.Column<long>(type: "bigint", nullable: true),
                    estimated_cost_usd = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_messages", x => x.id);
                    table.CheckConstraint("ck_chat_messages_role", "role IN ('user', 'assistant', 'tool')");
                    table.CheckConstraint("ck_chat_messages_status", "status IN ('completed', 'stopped', 'failed')");
                    table.ForeignKey(
                        name: "FK_chat_messages_chat_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalTable: "chat_conversations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversations_client_id",
                table: "chat_conversations",
                column: "client_id");

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversations_last_message_at",
                table: "chat_conversations",
                column: "last_message_at");

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversations_tenant_id",
                table: "chat_conversations",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversations_user_client_last_message",
                table: "chat_conversations",
                columns: new[] { "user_id", "client_id", "last_message_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ux_chat_messages_conversation_sequence",
                table: "chat_messages",
                columns: new[] { "conversation_id", "sequence" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "chat_messages");

            migrationBuilder.DropTable(
                name: "chat_conversations");
        }
    }
}
