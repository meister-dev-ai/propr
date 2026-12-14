using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPullRequestListRepositories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pull_request_list_repositories",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_scope_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    provider_project_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    repository_owner = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    repository_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    owner_display_name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    display_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_request_list_repositories", x => x.id);
                    table.ForeignKey(
                        name: "FK_pull_request_list_repositories_client_scm_scopes_scope_id",
                        column: x => x.scope_id,
                        principalTable: "client_scm_scopes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_pull_request_list_repositories_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_pull_request_list_repositories_client_id",
                table: "pull_request_list_repositories",
                column: "client_id");

            migrationBuilder.CreateIndex(
                name: "ux_pull_request_list_repositories_scope_repository",
                table: "pull_request_list_repositories",
                columns: new[] { "scope_id", "provider_project_key", "repository_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pull_request_list_repositories");
        }
    }
}
