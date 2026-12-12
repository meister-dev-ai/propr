// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestIndex;

/// <summary>
///     A refresh of the pull request index removes the pause of automatic reviews of each pull request that it stores
///     as merged or closed.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed class PullRequestIndexSuppressionCleanupPostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private string _host = null!;
    private Guid _tenantId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;

        this._host = $"https://git-{Guid.NewGuid():N}.example.com";
        this._tenantId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Tenants.Add(
            new TenantRecord
            {
                Id = this._tenantId,
                Slug = $"tenant-{this._tenantId:N}",
                DisplayName = "Tenant",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CompleteSource_RemovesThePausesOfMergedAndClosedPullRequestsOfTheSourceOnly()
    {
        var (clientId, connectionId) = await this.SeedClientAsync();
        var (otherClientId, _) = await this.SeedClientAsync();
        var owner = Guid.NewGuid();
        // The index source records the coordinates in upper case and with a trailing slash, and the stop in lower case;
        // the cleanup compares both in the normalized form of the suppression key.
        var sourceId = await this.SeedLeasedSourceAsync(clientId, connectionId, owner);
        var suppressions = new PullRequestReviewSuppressionStore(new TestDbContextFactory(this._dbOptions));
        foreach (var number in new[] { 7, 8, 9 })
        {
            await suppressions.SuppressAsync(this.Pause(clientId, number, this._host, "acme", "r-1"));
        }

        await suppressions.SuppressAsync(this.Pause(otherClientId, 7, this._host, "acme", "r-1"));
        await suppressions.SuppressAsync(this.Pause(clientId, 7, this._host, "acme", "r-2"));

        var completed = await this.CompleteAsync(
            sourceId,
            owner,
            [Entry(sourceId, 7, CodeReviewState.Merged), Entry(sourceId, 8, CodeReviewState.Open), Entry(sourceId, 9, CodeReviewState.Closed)]);

        Assert.Equal(PullRequestIndexCompletion.Stored, completed);
        var remaining = await suppressions.ListAsync([clientId, otherClientId]);
        Assert.Equal(
            [(clientId, "r-1", 8), (clientId, "r-2", 7), (otherClientId, "r-1", 7)],
            remaining.Select(pause => (pause.Key.ClientId, pause.Key.RepositoryId, pause.Key.PullRequestId))
                .OrderBy(pause => pause.ClientId == clientId ? 0 : 1)
                .ThenBy(pause => pause.RepositoryId, StringComparer.Ordinal)
                .ToList());
    }

    // An entry that an earlier refresh stored as closed can belong to a pull request that was reopened since, so only the
    // pull requests that this refresh lists as merged or closed lose their pause.
    [Fact]
    public async Task CompleteSource_KeepsThePauseOfAPullRequestThatAnEarlierRefreshStoredAsClosed()
    {
        var (clientId, connectionId) = await this.SeedClientAsync();
        var owner = Guid.NewGuid();
        var sourceId = await this.SeedLeasedSourceAsync(clientId, connectionId, owner);
        var suppressions = new PullRequestReviewSuppressionStore(new TestDbContextFactory(this._dbOptions));
        Assert.Equal(PullRequestIndexCompletion.Stored, await this.CompleteAsync(sourceId, owner, [Entry(sourceId, 9, CodeReviewState.Closed)]));
        await suppressions.SuppressAsync(this.Pause(clientId, 9, this._host, "acme", "r-1"));
        await this.LeaseAgainAsync(sourceId, owner);

        Assert.Equal(
            PullRequestIndexCompletion.Stored,
            await this.CompleteAsync(sourceId, owner, [Entry(sourceId, 8, CodeReviewState.Open)], Now.AddMinutes(15)));

        Assert.Equal(9, Assert.Single(await suppressions.ListAsync([clientId])).Key.PullRequestId);
    }

    // A stop recorded after the refresh started can come after the listing, so the refresh leaves it in place.
    [Fact]
    public async Task CompleteSource_KeepsAPauseRecordedAfterTheRefreshStarted()
    {
        var (clientId, connectionId) = await this.SeedClientAsync();
        var owner = Guid.NewGuid();
        var sourceId = await this.SeedLeasedSourceAsync(clientId, connectionId, owner);
        var suppressions = new PullRequestReviewSuppressionStore(new TestDbContextFactory(this._dbOptions));
        await suppressions.SuppressAsync(this.Pause(clientId, 7, this._host, "acme", "r-1", Now.AddSeconds(30)));

        Assert.Equal(PullRequestIndexCompletion.Stored, await this.CompleteAsync(sourceId, owner, [Entry(sourceId, 7, CodeReviewState.Merged)]));

        Assert.Single(await suppressions.ListAsync([clientId]));
    }

    // The refresh holds its lease from Now on unless written otherwise, completes a minute later and makes the source
    // due again ten minutes after that.
    private Task<PullRequestIndexCompletion> CompleteAsync(
        Guid sourceId,
        Guid owner,
        IReadOnlyList<PullRequestIndexEntry> entries,
        DateTimeOffset? leasedAt = null)
    {
        var start = leasedAt ?? Now;
        return new PullRequestIndexStore(new TestDbContextFactory(this._dbOptions)).CompleteSourceAsync(
            sourceId,
            owner,
            entries,
            start,
            null,
            null,
            start,
            start.AddMinutes(1),
            start.AddMinutes(11),
            Now.AddDays(-30),
            default);
    }

    private async Task LeaseAgainAsync(Guid sourceId, Guid owner)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        await db.PullRequestIndexSources
            .Where(source => source.Id == sourceId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(source => source.LeaseOwner, owner)
                .SetProperty(source => source.LeaseUntil, Now.AddMinutes(5)));
    }

    private static PullRequestIndexEntry Entry(Guid sourceId, int number, CodeReviewState state) =>
        new(
            sourceId,
            new PullRequestIndexItem(
                number,
                $"{number}",
                $"Pull request {number}",
                state,
                null,
                Now.AddDays(-1),
                Now.AddHours(-1),
                state is CodeReviewState.Merged or CodeReviewState.Closed ? Now.AddHours(-1) : null,
                "feature",
                "main",
                $"head-{number}",
                null,
                null,
                null),
            PullRequestBuildStatus.None,
            [],
            null,
            null);

    // A user recorded the pause ten minutes before the refresh started unless written otherwise.
    private PullRequestReviewSuppression Pause(
        Guid clientId,
        int number,
        string scope,
        string project,
        string repository,
        DateTimeOffset? suppressedAt = null) =>
        new(new PullRequestReviewSuppressionKey(clientId, scope, project, repository, number), $"head-{number}", null, suppressedAt ?? Now.AddMinutes(-10));

    private async Task<(Guid ClientId, Guid ConnectionId)> SeedClientAsync()
    {
        var clientId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Clients.Add(
            new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId,
                ClientId = clientId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = this._host,
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = "Forgejo",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return (clientId, connectionId);
    }

    private async Task<Guid> SeedLeasedSourceAsync(Guid clientId, Guid connectionId, Guid owner)
    {
        var sourceId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.PullRequestIndexSources.Add(
            new PullRequestIndexSourceRecord
            {
                Id = sourceId,
                ClientId = clientId,
                ConnectionId = connectionId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = this._host,
                ProviderScopePath = $"{this._host.ToUpperInvariant()}/",
                ProviderProjectKey = "ACME",
                RepositoryId = "R-1",
                RepositoryOwner = "acme",
                RepositoryPath = "acme/shop",
                RepositoryName = "shop",
                OwnerDisplayName = "acme",
                DisplayPath = "acme/shop",
                NextRefreshAt = Now,
                LeaseOwner = owner,
                LeaseUntil = Now.AddMinutes(5),
            });
        await db.SaveChangesAsync();
        return sourceId;
    }
}
