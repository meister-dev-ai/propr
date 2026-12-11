using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestFilterSets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<string>>(
                name: "area_paths",
                table: "pull_request_index_entries",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "classification_attempted_at",
                table: "pull_request_index_entries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "classified_at",
                table: "pull_request_index_entries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "classified_head_sha",
                table: "pull_request_index_entries",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "classified_updated_at",
                table: "pull_request_index_entries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "teams",
                table: "pull_request_index_entries",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "pull_request_filter_sets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: true),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name_key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    filters = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_filter_sets", x => x.id);
                    table.ForeignKey(
                        name: "FK_pull_request_filter_sets_app_users_user_id",
                        column: x => x.user_id,
                        principalTable: "app_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_pull_request_filter_sets_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_filter_sets_client_id",
                table: "pull_request_filter_sets",
                column: "client_id");

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_filter_sets_name",
                table: "pull_request_filter_sets",
                columns: new[] { "user_id", "name_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pull_request_filter_sets");

            migrationBuilder.DropColumn(
                name: "area_paths",
                table: "pull_request_index_entries");

            migrationBuilder.DropColumn(
                name: "classification_attempted_at",
                table: "pull_request_index_entries");

            migrationBuilder.DropColumn(
                name: "classified_at",
                table: "pull_request_index_entries");

            migrationBuilder.DropColumn(
                name: "classified_head_sha",
                table: "pull_request_index_entries");

            migrationBuilder.DropColumn(
                name: "classified_updated_at",
                table: "pull_request_index_entries");

            migrationBuilder.DropColumn(
                name: "teams",
                table: "pull_request_index_entries");
        }
    }
}
