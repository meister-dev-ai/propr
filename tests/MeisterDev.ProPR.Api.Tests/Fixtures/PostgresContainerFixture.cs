// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace MeisterDev.ProPR.Api.Tests.Fixtures;

/// <summary>
///     Uses <c>DB_CONNECTION_STRING</c> when provided; otherwise starts a single PostgreSQL
///     container once for the entire "PostgresApiIntegration" collection. Shared by
///     <see cref="PrCrawlRestartTests" /> and <see cref="StartupRecoveryTests" /> so only one
///     database lifecycle is needed for the two tests.
/// </summary>
public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private string? _connectionString;
    private PostgreSqlContainer? _postgres;
    private string? _skipReason;

    public bool IsAvailable => this._skipReason is null;

    public string ConnectionString => this._connectionString
                                      ?? throw new InvalidOperationException("Postgres container fixture has not been initialized.");

    public async Task InitializeAsync()
    {
        var externalConnectionString = Environment.GetEnvironmentVariable("DB_CONNECTION_STRING")?.Trim();
        if (!string.IsNullOrWhiteSpace(externalConnectionString))
        {
            this._connectionString = PostgresTestConnections.WithShortIdleLifetime(externalConnectionString);
            if (await this.TryMigrateAsync())
            {
                return;
            }

            this._connectionString = null;
        }

        if (string.IsNullOrWhiteSpace(this._connectionString))
        {
            try
            {
                await TestContainerOwner.RemoveContainersOfEndedProcessesAsync(null);

                this._postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17")
                    .WithLabel(TestContainerOwner.Label, TestContainerOwner.Current)
                    .Build();

                await this._postgres.StartAsync();
                this._connectionString = PostgresTestConnections.WithShortIdleLifetime(this._postgres.GetConnectionString());
            }
            catch (DockerUnavailableException ex)
            {
                this._skipReason =
                    "Skipping PostgresApiIntegration tests because Docker is unavailable. " +
                    "Start Docker Desktop or Podman, or run the DB-backed tests with DB_CONNECTION_STRING pointing at a PostgreSQL instance. " +
                    $"Original error: {ex.Message}";
                return;
            }
            catch (ResourceReaperException ex)
            {
                this._skipReason =
                    "Skipping PostgresApiIntegration tests because Testcontainers could not start its resource reaper. " +
                    "Start Docker Desktop or Podman, or run the DB-backed tests with DB_CONNECTION_STRING pointing at a PostgreSQL instance. " +
                    $"Original error: {ex.Message}";
                return;
            }
        }

        await this.TryMigrateAsync(true);
    }

    public async Task DisposeAsync()
    {
        // A container whose start failed, for example on its readiness check, still exists and is removed as
        // well.
        if (this._postgres is not null)
        {
            await this._postgres.DisposeAsync();
        }
    }

    public void SkipIfUnavailable()
    {
        Skip.If(this._skipReason is not null, this._skipReason);
    }

    private async Task<bool> TryMigrateAsync(bool throwOnFailure = false)
    {
        if (string.IsNullOrWhiteSpace(this._connectionString))
        {
            return false;
        }

        try
        {
            var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
                .UseNpgsql(this.ConnectionString, o => o.UseVector())
                .Options;

            await using var ctx = new MeisterProPRDbContext(options);
            await ctx.Database.MigrateAsync();
            return true;
        }
        catch (NpgsqlException) when (!throwOnFailure)
        {
            return false;
        }
    }
}

/// <summary>
///     Collection definition that wires <see cref="PostgresContainerFixture" /> for all tests
///     marked with <c>[Collection("PostgresApiIntegration")]</c>.
/// </summary>
[CollectionDefinition("PostgresApiIntegration")]
public sealed class PostgresApiIntegrationCollection : ICollectionFixture<PostgresContainerFixture>
{
    // Marker class — no members needed.
}
