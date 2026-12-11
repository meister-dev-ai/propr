using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeisterDev.ProPR.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddApproximateCostFlags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "cost_is_approximate",
                table: "client_token_usage_samples",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // A stored sample without a cost left the cost of its usage out, so it is approximate.
            migrationBuilder.Sql("UPDATE client_token_usage_samples SET cost_is_approximate = true WHERE estimated_cost_usd IS NULL;");

            migrationBuilder.AddColumn<bool>(
                name: "cost_is_approximate",
                table: "chat_turns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // A turn with model calls and without a cost had no priced call. A turn that mixed priced and unpriced calls
            // stays exact, because its row does not show the unpriced call.
            migrationBuilder.Sql("UPDATE chat_turns SET cost_is_approximate = true WHERE model_calls > 0 AND estimated_cost_usd IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cost_is_approximate",
                table: "client_token_usage_samples");

            migrationBuilder.DropColumn(
                name: "cost_is_approximate",
                table: "chat_turns");
        }
    }
}
