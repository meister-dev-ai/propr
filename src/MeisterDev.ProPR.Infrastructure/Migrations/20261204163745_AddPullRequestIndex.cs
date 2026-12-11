using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pull_request_index_clients",
                columns: table => new
                {
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sources_refreshed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_sources_refresh_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    forced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lease_owner = table.Column<Guid>(type: "uuid", nullable: true),
                    lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_failure = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_index_clients", x => x.client_id);
                    table.ForeignKey(
                        name: "FK_pull_request_index_clients_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "pull_request_index_sources",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<int>(type: "integer", nullable: false),
                    host_base_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    provider_scope_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    provider_project_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    repository_owner = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    owner_display_name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    display_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    watermark = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    refreshed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_refresh_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    lease_owner = table.Column<Guid>(type: "uuid", nullable: true),
                    lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_failure = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    details_failure = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_index_sources", x => x.id);
                    table.ForeignKey(
                        name: "FK_pull_request_index_sources_client_scm_connections_connectio~",
                        column: x => x.connection_id,
                        principalTable: "client_scm_connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_pull_request_index_sources_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "pull_request_index_entries",
                columns: table => new
                {
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    external_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    title = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    state = table.Column<int>(type: "integer", nullable: false),
                    author_login = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    author_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    source_branch = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    target_branch = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    head_sha = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    provider_revision_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    web_url = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    build_status = table.Column<int>(type: "integer", nullable: false),
                    reviewers_from_list = table.Column<bool>(type: "boolean", nullable: false),
                    reviewers = table.Column<string>(type: "jsonb", nullable: false),
                    vote_summary = table.Column<int>(type: "integer", nullable: false),
                    details_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    details_head_sha = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    details_updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    details_attempted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    head_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_index_entries", x => new { x.source_id, x.number });
                    table.ForeignKey(
                        name: "FK_pull_request_index_entries_pull_request_index_sources_sourc~",
                        column: x => x.source_id,
                        principalTable: "pull_request_index_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_index_entries_source_state",
                table: "pull_request_index_entries",
                columns: new[] { "source_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_index_entries_updated_at",
                table: "pull_request_index_entries",
                column: "updated_at");

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_index_sources_connection_id",
                table: "pull_request_index_sources",
                column: "connection_id");

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_index_sources_repository",
                table: "pull_request_index_sources",
                columns: new[] { "client_id", "provider", "host_base_url", "provider_scope_path", "provider_project_key", "repository_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pull_request_index_clients");

            migrationBuilder.DropTable(
                name: "pull_request_index_entries");

            migrationBuilder.DropTable(
                name: "pull_request_index_sources");
        }
    }
}
