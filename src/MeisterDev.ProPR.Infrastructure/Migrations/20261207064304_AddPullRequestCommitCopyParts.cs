using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestCommitCopyParts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts",
                sql: "kind IN ('overview', 'threads', 'files', 'diff', 'revisions', 'readiness', 'commits', 'commit-files', 'commit-diff')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The earlier constraint does not admit the commits of the copies and their changes, so they go first. ProPR
            // reads them from the provider again on the next request.
            migrationBuilder.Sql("DELETE FROM pull_request_view_copy_parts WHERE kind IN ('commits', 'commit-files', 'commit-diff');");

            migrationBuilder.DropCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_pull_request_view_copy_parts_kind",
                table: "pull_request_view_copy_parts",
                sql: "kind IN ('overview', 'threads', 'files', 'diff', 'revisions', 'readiness')");
        }
    }
}
