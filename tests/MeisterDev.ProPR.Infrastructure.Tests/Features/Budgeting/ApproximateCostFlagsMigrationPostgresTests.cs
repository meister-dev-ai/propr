// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Tests.Features.TenantData;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Budgeting;

/// <summary>The migration that adds the approximate cost flags, applied to a database with stored daily usage samples.</summary>
[Collection("PostgresIntegration1")]
public sealed class ApproximateCostFlagsMigrationPostgresTests(PostgresContainerFixture fixture)
{
    private const string Previous = "20261209135641_AddChatTurns";

    // A stored sample without a cost left the cost of its usage out, so the migration marks it approximate. A priced
    // sample stays exact, because the migration cannot know whether an unpriced call merged into it. The same holds for the
    // turns of the chat, and a turn without a model call has no cost to leave out.
    [Fact]
    public async Task UsageWithoutACostBecomesApproximateAndPricedUsageStaysExact()
    {
        fixture.SkipIfUnavailable();
        var database = $"approximate_cost_migration_{Guid.NewGuid():N}";
        await fixture.CreateDatabaseAtMigrationAsync(database, Previous);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database, Pooling = false }.ConnectionString;
        try
        {
            Guid client;
            await using (var before = new NpgsqlConnection(connectionString))
            {
                await before.OpenAsync();
                var seeder = new SchemaRowSeeder(before);
                var tenant = (Guid)(await seeder.InsertAsync(
                    "tenants",
                    new Dictionary<string, object> { ["slug"] = database, ["display_name"] = "Approximate cost migration" }))!;
                client = (Guid)(await seeder.InsertAsync(
                    "clients",
                    new Dictionary<string, object> { ["tenant_id"] = tenant, ["display_name"] = "Approximate cost migration" }))!;
                var date = DateOnly.FromDateTime(DateTime.UtcNow);
                await seeder.InsertAsync(
                    "client_token_usage_samples",
                    new Dictionary<string, object> { ["client_id"] = client, ["model_id"] = "unpriced-model", ["date"] = date });
                await seeder.InsertAsync(
                    "client_token_usage_samples",
                    new Dictionary<string, object> { ["client_id"] = client, ["model_id"] = "gpt-4o", ["date"] = date, ["estimated_cost_usd"] = 0.5m });
                foreach (var (code, calls, cost) in new[] { ("unpriced", 2, (decimal?)null), ("priced", 1, 0.5m), ("no call", 0, null) })
                {
                    var conversation = (Guid)(await seeder.InsertAsync(
                        "chat_conversations", new Dictionary<string, object> { ["client_id"] = client, ["tenant_id"] = tenant, ["kind"] = "general" }))!;
                    var turn = new Dictionary<string, object>
                    {
                        ["conversation_id"] = conversation,
                        ["client_id"] = client, ["tenant_id"] = tenant, ["status"] = "completed", ["error_code"] = code, ["model_calls"] = calls,
                    };
                    if (cost is { } usd)
                    {
                        turn["estimated_cost_usd"] = usd;
                    }

                    await seeder.InsertAsync("chat_turns", turn);
                }
            }

            await using (var db = new MeisterProPRDbContext(
                             new DbContextOptionsBuilder<MeisterProPRDbContext>()
                                 .UseNpgsql(connectionString, options => options.UseVector()).Options))
            {
                await db.Database.MigrateAsync();
            }

            await using var after = new NpgsqlConnection(connectionString);
            await after.OpenAsync();
            await using var samples = new NpgsqlCommand(
                $"SELECT string_agg(model_id || '=' || cost_is_approximate, ',' ORDER BY model_id) FROM client_token_usage_samples WHERE client_id = '{client}'",
                after);
            Assert.Equal("gpt-4o=false,unpriced-model=true", await samples.ExecuteScalarAsync());
            await using var turns = new NpgsqlCommand(
                $"SELECT string_agg(error_code || '=' || cost_is_approximate, ',' ORDER BY error_code) FROM chat_turns WHERE client_id = '{client}'",
                after);
            Assert.Equal("no call=false,priced=false,unpriced=true", await turns.ExecuteScalarAsync());
        }
        finally
        {
            await using var admin = new NpgsqlConnection(fixture.ConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
