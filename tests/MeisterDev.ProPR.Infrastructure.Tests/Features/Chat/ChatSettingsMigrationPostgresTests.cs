// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Tests.Features.TenantData;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Chat;

/// <summary>The migration that adds the chat settings, applied to a database with a tenant, a client and an AI connection.</summary>
[Collection("PostgresIntegration3")]
public sealed class ChatSettingsMigrationPostgresTests(PostgresContainerFixture fixture)
{
    private const string Previous = "20261207064304_AddPullRequestCommitCopyParts";

    // A tenant that existed before the migration leaves the decision to the installation variable and keeps
    // conversations as long as the installation does; a tenant connection does not offer chat until a tenant
    // administrator allows it. A client without settings rows reads no chat model and the scope of every SCM scope and
    // every ProCursor source.
    [Fact]
    public async Task ExistingRowsGetTheDefaultsOfTheNewColumns()
    {
        fixture.SkipIfUnavailable();
        var database = $"chat_migration_{Guid.NewGuid():N}";
        await fixture.CreateDatabaseAtMigrationAsync(database, Previous);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database, Pooling = false }.ConnectionString;
        try
        {
            Guid tenant;
            Guid client;
            Guid connection;
            await using (var before = new NpgsqlConnection(connectionString))
            {
                await before.OpenAsync();
                var seeder = new SchemaRowSeeder(before);
                tenant = (Guid)(await seeder.InsertAsync(
                    "tenants",
                    new Dictionary<string, object> { ["slug"] = database, ["display_name"] = "Chat migration" }))!;
                client = (Guid)(await seeder.InsertAsync(
                    "clients",
                    new Dictionary<string, object> { ["tenant_id"] = tenant, ["display_name"] = "Chat migration" }))!;
                connection = (Guid)(await seeder.InsertAsync(
                    "ai_connection_profiles",
                    new Dictionary<string, object> { ["tenant_id"] = tenant, ["display_name"] = "Tenant connection" }))!;
            }

            await using var db = new MeisterProPRDbContext(
                new DbContextOptionsBuilder<MeisterProPRDbContext>()
                    .UseNpgsql(connectionString, options => options.UseVector()).Options);
            await db.Database.MigrateAsync();

            await using var after = new NpgsqlConnection(connectionString);
            await after.OpenAsync();
            await using var tenantRow = new NpgsqlCommand($"SELECT chat_policy, chat_retention_days IS NULL FROM tenants WHERE id = '{tenant}'", after);
            await using (var reader = await tenantRow.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal("installation_default", reader.GetString(0));
                Assert.True(reader.GetBoolean(1));
            }

            await using var connectionRow = new NpgsqlCommand($"SELECT chat_use_allowed FROM ai_connection_profiles WHERE id = '{connection}'", after);
            Assert.Equal(false, await connectionRow.ExecuteScalarAsync());

            var store = new ChatSettingsStore(db);
            var chatClient = await store.GetClientAsync(client);
            Assert.Equal(ChatPolicy.InstallationDefault, chatClient!.Policy);
            Assert.Null(chatClient.RetentionDays);
            var settings = await store.GetSettingsAsync(client);
            Assert.Empty(settings.Models);
            Assert.Equal(ChatScmScopeMode.All, settings.Scope.ScmScopeMode);
            Assert.Equal(ChatProCursorSourceMode.All, settings.Scope.ProCursorSourceMode);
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
