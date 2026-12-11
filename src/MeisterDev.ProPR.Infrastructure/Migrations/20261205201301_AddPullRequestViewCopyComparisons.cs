using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestViewCopyComparisons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_pull_request_view_copy_parts_part",
                table: "pull_request_view_copy_parts");

            migrationBuilder.AddColumn<string>(
                name: "compare_to",
                table: "pull_request_view_copy_parts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_view_copy_parts_part",
                table: "pull_request_view_copy_parts",
                columns: new[] { "copy_id", "kind", "revision_key", "compare_to", "file_path" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A file list and the diffs of a comparison differ from those of the whole pull request only in compare_to,
            // so the earlier unique index would refuse them. The copy is temporary, and the provider returns them again.
            migrationBuilder.Sql("DELETE FROM pull_request_view_copy_parts WHERE compare_to <> '';");

            migrationBuilder.DropIndex(
                name: "ux_pull_request_view_copy_parts_part",
                table: "pull_request_view_copy_parts");

            migrationBuilder.DropColumn(
                name: "compare_to",
                table: "pull_request_view_copy_parts");

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_view_copy_parts_part",
                table: "pull_request_view_copy_parts",
                columns: new[] { "copy_id", "kind", "revision_key", "file_path" },
                unique: true);
        }
    }
}
