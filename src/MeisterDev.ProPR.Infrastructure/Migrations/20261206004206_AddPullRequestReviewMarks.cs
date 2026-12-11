using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestReviewMarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts");

            migrationBuilder.CreateTable(
                name: "pull_request_review_marks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<int>(type: "integer", nullable: false),
                    host_base_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    file_path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    head_sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    diff_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    marked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_review_marks", x => x.id);
                    table.ForeignKey(
                        name: "FK_pull_request_review_marks_app_users_user_id",
                        column: x => x.user_id,
                        principalTable: "app_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_pull_request_review_marks_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts",
                sql: "kind IN ('overview', 'threads', 'files', 'diff', 'revisions')");

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_review_marks_pull_request",
                table: "pull_request_review_marks",
                columns: new[] { "client_id", "provider", "host_base_url", "repository_id", "number" });

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_review_marks_file",
                table: "pull_request_review_marks",
                columns: new[] { "user_id", "client_id", "provider", "host_base_url", "repository_id", "number", "file_path" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pull_request_review_marks");

            // The earlier constraint does not admit the revision lists of the copies, so they go first. ProPR reads them from
            // the provider again on the next request.
            migrationBuilder.Sql("DELETE FROM pull_request_view_copy_parts WHERE kind = 'revisions';");

            migrationBuilder.DropCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts",
                sql: "kind IN ('overview', 'threads', 'files', 'diff')");
        }
    }
}
