using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestReviewSuppressions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pull_request_review_suppressions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_scope_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    provider_project_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    pull_request_id = table.Column<int>(type: "integer", nullable: false),
                    head_sha = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    suppressed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    suppressed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_review_suppressions", x => x.id);
                    table.ForeignKey(
                        name: "FK_pull_request_review_suppressions_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_review_suppressions_pull_request",
                table: "pull_request_review_suppressions",
                columns: new[] { "client_id", "provider_scope_path", "provider_project_key", "repository_id", "pull_request_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pull_request_review_suppressions");
        }
    }
}
