// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestView;

/// <summary>
///     The rollback of the migration that adds the reviewed marks and the revision lists of the temporary copy. The earlier
///     check constraint of the copy parts does not admit a revision list, so the rollback deletes the revision lists and
///     keeps the other parts.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed class AddPullRequestReviewMarksMigrationTests(PostgresContainerFixture fixture)
{
    private const string PreviousMigration = "AddPullRequestViewCopyComparisons";
    private const string MarksMigration = "AddPullRequestReviewMarks";

    [Fact]
    public async Task RollingBack_DeletesTheRevisionLists_DropsTheMarks_AndKeepsTheOtherParts()
    {
        fixture.SkipIfUnavailable();

        var databaseName = $"propr_review_marks_{Guid.NewGuid():N}";
        var adminConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString).ConnectionString;
        var scratch = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName }.ConnectionString;

        try
        {
            await fixture.CreateDatabaseAtMigrationAsync(databaseName, MarksMigration);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // The scratch database keeps the rolled back schema away from the shared one. A server reached through
            // DB_CONNECTION_STRING may not grant the role CREATEDB.
            Skip.If(
                true,
                "Skipping the rollback test of the reviewed marks because the configured role may not CREATE DATABASE. "
                + "Grant the role CREATEDB, or let the fixture start its own PostgreSQL container.");
            return;
        }

        try
        {
            await using var context = CreateDbContext(scratch);
            var clientId = await HistoricalSchemaSeed.SeedClientAsync(context, "Review Marks Migration");
            var connectionId = Guid.NewGuid();
            var copyId = Guid.NewGuid();
            await context.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO client_scm_connections
                    (id, client_id, provider, authentication_kind, display_name, encrypted_secret_material, host_base_url, created_at, updated_at)
                VALUES ({0}, {1}, 0, 0, 'Marks', 'secret', 'https://dev.azure.com/org', now(), now());
                """,
                connectionId,
                clientId);
            await context.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO pull_request_view_copies
                    (id, client_id, connection_id, provider, host_base_url, repository_id, number, last_viewed_at, created_at)
                VALUES ({0}, {1}, {2}, 0, 'https://dev.azure.com/org', 'repo', 7, now(), now());
                """,
                copyId,
                clientId,
                connectionId);
            await context.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO pull_request_view_copy_parts (id, copy_id, kind, revision_key, compare_to, file_path, content, size_bytes, read_at)
                VALUES (gen_random_uuid(), {0}, 'files', 'head:base:1', '', '', 'all changes', 11, now()),
                       (gen_random_uuid(), {0}, 'revisions', 'head:base:1', '', '', 'the revisions', 13, now());
                """,
                copyId);

            await context.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(PreviousMigration);

            var kept = await context.Database
                .SqlQueryRaw<string>("SELECT content AS \"Value\" FROM pull_request_view_copy_parts")
                .ToListAsync();
            var marksTables = await context.Database
                .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_name = 'pull_request_review_marks'")
                .SingleAsync();
            Assert.Equal(["all changes"], kept);
            Assert.Equal(0, marksTables);
        }
        finally
        {
            await using var admin = new NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE);", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static MeisterProPRDbContext CreateDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(connectionString, o => o.UseVector())
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        return new MeisterProPRDbContext(options);
    }
}
