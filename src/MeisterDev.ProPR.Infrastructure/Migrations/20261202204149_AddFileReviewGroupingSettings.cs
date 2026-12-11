using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddFileReviewGroupingSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "group_file_review_max_input_tokens",
                table: "review_jobs",
                type: "integer",
                nullable: false,
                defaultValue: 80000);

            migrationBuilder.AddColumn<bool>(
                name: "group_file_reviews",
                table: "review_jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "group_file_review_max_input_tokens",
                table: "clients",
                type: "integer",
                nullable: false,
                defaultValue: 80000);

            migrationBuilder.AddColumn<bool>(
                name: "group_file_reviews",
                table: "clients",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "group_file_review_max_input_tokens",
                table: "review_jobs");

            migrationBuilder.DropColumn(
                name: "group_file_reviews",
                table: "review_jobs");

            migrationBuilder.DropColumn(
                name: "group_file_review_max_input_tokens",
                table: "clients");

            migrationBuilder.DropColumn(
                name: "group_file_reviews",
                table: "clients");
        }
    }
}
