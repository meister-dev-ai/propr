// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;
using MeisterDev.ProPR.TestSupport;
using MeisterDev.ProPR.Infrastructure.Features.Mentions.Persistence;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories;

/// <summary>
///     Integration tests for <see cref="EfMentionScanRepository" /> against a real PostgreSQL instance.
/// </summary>
[Collection("PostgresIntegration3")]
public sealed class EfMentionScanRepositoryTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    // Deterministic GUIDs so FK constraints are satisfied across test runs.
    private static readonly Guid SeedClientId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid ConfigId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private MeisterProPRDbContext _dbContext = null!;
    private EfMentionScanRepository _repo = null!;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();

        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._dbContext = new MeisterProPRDbContext(options);

        // Seed client + mention config for FK constraints. A watermark says how far one mention
        // configuration has scanned, so that is what it hangs off.
        if (!await this._dbContext.Clients.AnyAsync(c => c.Id == SeedClientId))
        {
            this._dbContext.Clients.Add(
                new ClientRecord
                {
                    Id = SeedClientId,
                    TenantId = TenantCatalog.SystemTenantId,
                    DisplayName = "Test Scan Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await this._dbContext.SaveChangesAsync();
        }

        if (!await this._dbContext.MentionConfigurations.AnyAsync(c => c.Id == ConfigId))
        {
            this._dbContext.MentionConfigurations.Add(
                new MentionConfigurationRecord
                {
                    Id = ConfigId,
                    ClientId = SeedClientId,
                    OrganizationUrl = "https://dev.azure.com/test-org",
                    ProjectId = "test-proj",
                    ScanIntervalSeconds = 60,
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    RepoFilters =
                    [
                        new MentionRepoFilterRecord
                        {
                            Id = Guid.NewGuid(),
                            RepositoryId = "test-repo",
                            ClaimedAt = DateTimeOffset.UtcNow,
                        },
                    ],
                });
            await this._dbContext.SaveChangesAsync();
        }

        await this._dbContext.MentionProjectScans.ExecuteDeleteAsync();
        await this._dbContext.MentionPrScans.ExecuteDeleteAsync();
        this._repo = new EfMentionScanRepository(this._dbContext);
    }

    public async Task DisposeAsync()
    {
        if (this._dbContext is not null)
        {
            await this._dbContext.DisposeAsync();
        }
    }


    [Fact]
    public async Task UnrelatedConfigurationPatch_PreservesFilterIdentityAndClaimTime()
    {
        var repository = new MentionConfigurationRepository(this._dbContext);
        var before = await repository.GetByIdAsync(ConfigId);
        var original = Assert.Single(before!.RepoFilters);

        Assert.True(await repository.UpdateAsync(ConfigId, SeedClientId, 120, null, null));

        var after = await repository.GetByIdAsync(ConfigId);
        var retained = Assert.Single(after!.RepoFilters);
        Assert.Equal(original.Id, retained.Id);
        Assert.Equal(original.RepositoryId, retained.RepositoryId);
        Assert.Equal(original.ClaimedAt, retained.ClaimedAt);
        Assert.Equal(120, after.ScanIntervalSeconds);
    }

    [Fact]
    public async Task GetProjectScanAsync_WhenNotExists_ReturnsNull()
    {
        var result = await this._repo.GetProjectScanAsync(Guid.NewGuid());
        Assert.Null(result);
    }

    [Fact]
    public async Task UpsertProjectScanAsync_ThenGet_ReturnsSavedWatermark()
    {
        var lastScanned = DateTimeOffset.UtcNow.AddMinutes(-5);
        var scan = new MentionProjectScan(Guid.NewGuid(), ConfigId, lastScanned);

        await this._repo.UpsertProjectScanAsync(scan);

        var retrieved = await this._repo.GetProjectScanAsync(ConfigId);
        Assert.NotNull(retrieved);
        Assert.Equal(ConfigId, retrieved.MentionConfigurationId);
        Assert.Equal(lastScanned.ToUnixTimeSeconds(), retrieved.LastScannedAt.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task UpsertProjectScanAsync_CalledTwice_UpdatesWatermark()
    {
        var scan = new MentionProjectScan(Guid.NewGuid(), ConfigId, DateTimeOffset.UtcNow.AddHours(-1));
        await this._repo.UpsertProjectScanAsync(scan);

        // Upsert with newer timestamp
        var newer = new MentionProjectScan(scan.Id, ConfigId, DateTimeOffset.UtcNow);
        await this._repo.UpsertProjectScanAsync(newer);

        var retrieved = await this._repo.GetProjectScanAsync(ConfigId);
        Assert.NotNull(retrieved);
        // Watermark should be updated (newer than 1 hour ago)
        Assert.True(retrieved.LastScannedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
    }


    [Fact]
    public async Task GetPrScanAsync_WhenNotExists_ReturnsNull()
    {
        var result = await this._repo.GetPrScanAsync(Guid.NewGuid(), "repo", 1);
        Assert.Null(result);
    }

    [Fact]
    public async Task UpsertPrScanAsync_ThenGet_ReturnsSavedWatermark()
    {
        var lastSeen = DateTimeOffset.UtcNow.AddMinutes(-10);
        var scan = new MentionPrScan(Guid.NewGuid(), ConfigId, "repo-1", 42, lastSeen);

        await this._repo.UpsertPrScanAsync(scan);

        var retrieved = await this._repo.GetPrScanAsync(ConfigId, "repo-1", 42);
        Assert.NotNull(retrieved);
        Assert.Equal(42, retrieved.PullRequestId);
        Assert.Equal(lastSeen.ToUnixTimeSeconds(), retrieved.LastCommentSeenAt.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task UpsertPrScanAsync_CalledTwice_UpdatesWatermark()
    {
        var scan = new MentionPrScan(Guid.NewGuid(), ConfigId, "repo-2", 7, DateTimeOffset.UtcNow.AddHours(-2));
        await this._repo.UpsertPrScanAsync(scan);

        var updated = new MentionPrScan(scan.Id, ConfigId, "repo-2", 7, DateTimeOffset.UtcNow);
        await this._repo.UpsertPrScanAsync(updated);

        var retrieved = await this._repo.GetPrScanAsync(ConfigId, "repo-2", 7);
        Assert.NotNull(retrieved);
        Assert.True(retrieved.LastCommentSeenAt > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task UpsertPrScanAsync_DifferentPrs_StoresSeparately()
    {
        var scan1 = new MentionPrScan(Guid.NewGuid(), ConfigId, "repo", 1, DateTimeOffset.UtcNow);
        var scan2 = new MentionPrScan(Guid.NewGuid(), ConfigId, "repo", 2, DateTimeOffset.UtcNow);

        await this._repo.UpsertPrScanAsync(scan1);
        await this._repo.UpsertPrScanAsync(scan2);

        Assert.NotNull(await this._repo.GetPrScanAsync(ConfigId, "repo", 1));
        Assert.NotNull(await this._repo.GetPrScanAsync(ConfigId, "repo", 2));
        Assert.Null(await this._repo.GetPrScanAsync(ConfigId, "repo", 3));
    }
}
