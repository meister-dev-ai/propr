using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestViewCopies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pull_request_view_copies",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<int>(type: "integer", nullable: false),
                    host_base_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    head_sha = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    base_sha = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    iteration = table.Column<int>(type: "integer", nullable: true),
                    overview_read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    threads_read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    thread_count = table.Column<int>(type: "integer", nullable: true),
                    comment_count = table.Column<int>(type: "integer", nullable: true),
                    newest_activity_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    thread_stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    overview_stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    last_viewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    forced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lease_owner = table.Column<Guid>(type: "uuid", nullable: true),
                    lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_view_copies", x => x.id);
                    table.ForeignKey(
                        name: "FK_pull_request_view_copies_client_scm_connections_connection_~",
                        column: x => x.connection_id,
                        principalTable: "client_scm_connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_pull_request_view_copies_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "pull_request_view_copy_parts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    copy_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    revision_key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    file_path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    content = table.Column<string>(type: "text", nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_view_copy_parts", x => x.id);
                    table.CheckConstraint("ck_pull_request_view_copy_parts_kind", "kind IN ('overview', 'threads', 'files', 'diff')");
                    table.ForeignKey(
                        name: "FK_pull_request_view_copy_parts_pull_request_view_copies_copy_~",
                        column: x => x.copy_id,
                        principalTable: "pull_request_view_copies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_view_copies_connection_id",
                table: "pull_request_view_copies",
                column: "connection_id");

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_view_copies_last_viewed_at",
                table: "pull_request_view_copies",
                column: "last_viewed_at");

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_view_copies_pull_request",
                table: "pull_request_view_copies",
                columns: new[] { "client_id", "connection_id", "provider", "host_base_url", "repository_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_view_copy_parts_part",
                table: "pull_request_view_copy_parts",
                columns: new[] { "copy_id", "kind", "revision_key", "file_path" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pull_request_view_copy_parts");

            migrationBuilder.DropTable(
                name: "pull_request_view_copies");
        }
    }
}
