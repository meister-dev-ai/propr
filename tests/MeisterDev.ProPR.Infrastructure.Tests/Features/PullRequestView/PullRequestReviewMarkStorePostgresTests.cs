// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestView;

/// <summary>
///     The store of the reviewed marks of the PR view against PostgreSQL: the marks per user and file, the limit per pull
///     request, the cascade from the user and the client, and the purge after the pull request was closed. Every test works
///     with its own client and users.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed class PullRequestReviewMarkStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private const string Host = "https://git.example.com";

    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Before = Now - PullRequestReviewMarks.Retention;

    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private Guid _tenantId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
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

    // Each user keeps their own marks. Marking a file again moves its mark to the new head and the new diff version, and
    // an unmarked file loses its mark. The host and the repository of the identity are stored without case and trailing
    // slash, so a request that writes them differently finds the same marks.
    [Fact]
    public async Task KeepsTheMarksPerUserAndFile_AndMovesAMarkToTheNewHeadWhenMarkedAgain()
    {
        var (clientId, _) = await this.ClientAsync();
        var alice = await this.UserAsync();
        var bob = await this.UserAsync();
        var store = this.Store();
        var identity = Identity(42);

        Assert.True(
            await store.SetAsync(
                alice, clientId, identity, "h1", new Dictionary<string, string?> { ["src/a.ts"] = "version-1", ["src/b.ts"] = null }, [], Now,
                default));
        Assert.True(await store.SetAsync(bob, clientId, identity, "h1", Paths("src/a.ts"), [], Now, default));
        Assert.True(
            await store.SetAsync(
                alice, clientId, identity with { HostBaseUrl = Host.ToUpperInvariant() + "/", RepositoryId = "Acme/Shop" }, "h2",
                new Dictionary<string, string?> { ["src/a.ts"] = "version-2" }, ["src/b.ts"], Now.AddMinutes(5), default));

        var aliceMarks = await store.ReadAsync(alice, clientId, identity, default);
        var bobMarks = await store.ReadAsync(bob, clientId, identity, default);
        var otherPullRequest = await store.ReadAsync(alice, clientId, Identity(43), default);

        Assert.Equal([new PullRequestReviewMark("src/a.ts", "h2", Now.AddMinutes(5), "version-2")], aliceMarks);
        Assert.Equal([new PullRequestReviewMark("src/a.ts", "h1", Now)], bobMarks);
        Assert.Empty(otherPullRequest);
    }

    // A user holds at most 10,000 marks on a pull request. A change that adds a mark above the limit is refused as a whole;
    // a change that moves existing marks or replaces one mark with another stays within the limit.
    [Fact]
    public async Task RefusesAChangeThatExceedsTheLimitOfMarks()
    {
        var (clientId, _) = await this.ClientAsync();
        var user = await this.UserAsync();
        var store = this.Store();
        var identity = Identity(42);
        var paths = Enumerable.Range(0, PullRequestReviewMarks.MaxMarksPerPullRequest).Select(index => $"src/file{index:00000}.ts").ToList();
        Assert.True(await store.SetAsync(user, clientId, identity, "h1", Paths([.. paths]), [], Now, default));

        var above = await store.SetAsync(user, clientId, identity, "h2", Paths("src/extra.ts"), [], Now, default);
        var moved = await store.SetAsync(user, clientId, identity, "h2", Paths(paths[0]), [], Now, default);
        var replaced = await store.SetAsync(user, clientId, identity, "h2", Paths("src/extra.ts"), [paths[1]], Now, default);

        Assert.False(above);
        Assert.True(moved);
        Assert.True(replaced);
        var marks = await store.ReadAsync(user, clientId, identity, default);
        Assert.Equal(PullRequestReviewMarks.MaxMarksPerPullRequest, marks.Count);
        Assert.Contains(marks, mark => mark.FilePath == "src/extra.ts");
        Assert.DoesNotContain(marks, mark => mark.FilePath == paths[1]);
    }

    [Fact]
    public async Task DeletingTheUserOrTheClientDeletesTheirMarks()
    {
        var (clientId, _) = await this.ClientAsync();
        var (otherClientId, _) = await this.ClientAsync();
        var deletedUser = await this.UserAsync();
        var keptUser = await this.UserAsync();
        var store = this.Store();
        await store.SetAsync(deletedUser, clientId, Identity(42), "h1", Paths("src/a.ts"), [], Now, default);
        await store.SetAsync(keptUser, clientId, Identity(42), "h1", Paths("src/a.ts"), [], Now, default);
        await store.SetAsync(keptUser, otherClientId, Identity(42), "h1", Paths("src/a.ts"), [], Now, default);

        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            await db.AppUsers.Where(user => user.Id == deletedUser).ExecuteDeleteAsync();
            await db.Clients.Where(client => client.Id == otherClientId).ExecuteDeleteAsync();
        }

        Assert.Empty(await store.ReadAsync(deletedUser, clientId, Identity(42), default));
        Assert.Single(await store.ReadAsync(keptUser, clientId, Identity(42), default));
        Assert.Empty(await store.ReadAsync(keptUser, otherClientId, Identity(42), default));
    }

    // The index of the client lists pull request 1 as merged for 31 days, pull request 2 as closed for 29 days, and pull
    // request 3 as closed for 31 days in one repository listing and as open in another one of the same client. Pull
    // requests 4 and 5 are not listed. The purge deletes the marks of pull request 1 and the old marks of pull request 4.
    [Fact]
    public async Task PurgeDeletesTheMarksOfPullRequestsClosedBeforeTheCutoff_AndTheOldMarksOfUnlistedPullRequests()
    {
        var (clientId, connectionId) = await this.ClientAsync();
        var (_, secondConnectionId) = await this.ConnectionAsync(clientId);
        var user = await this.UserAsync();
        var store = this.Store();
        var listing = await this.SourceAsync(clientId, connectionId, Host, "Acme/Shop");
        var secondListing = await this.SourceAsync(clientId, secondConnectionId, Host + "/", "acme/shop");
        await this.EntryAsync(listing, 1, CodeReviewState.Merged, Now.AddDays(-31));
        await this.EntryAsync(listing, 2, CodeReviewState.Closed, Now.AddDays(-29));
        await this.EntryAsync(listing, 3, CodeReviewState.Closed, Now.AddDays(-31));
        await this.EntryAsync(secondListing, 3, CodeReviewState.Open, null);
        foreach (var number in new[] { 1, 2, 3 })
        {
            await store.SetAsync(user, clientId, Identity(number), "h1", Paths("src/a.ts"), [], Now.AddDays(-40), default);
        }

        await store.SetAsync(user, clientId, Identity(4), "h1", Paths("src/a.ts"), [], Now.AddDays(-31), default);
        await store.SetAsync(user, clientId, Identity(5), "h1", Paths("src/a.ts"), [], Now.AddDays(-29), default);

        var deleted = await store.PurgeAsync(Before, default);

        Assert.True(deleted >= 2);
        Assert.Empty(await store.ReadAsync(user, clientId, Identity(1), default));
        Assert.Single(await store.ReadAsync(user, clientId, Identity(2), default));
        Assert.Single(await store.ReadAsync(user, clientId, Identity(3), default));
        Assert.Empty(await store.ReadAsync(user, clientId, Identity(4), default));
        Assert.Single(await store.ReadAsync(user, clientId, Identity(5), default));
    }

    private static PullRequestIdentity Identity(int number) => new(ScmProvider.Forgejo, Host, "acme/shop", number);

    // Marks the files without a diff version.
    private static Dictionary<string, string?> Paths(params string[] paths) => paths.ToDictionary(path => path, _ => (string?)null);

    private PullRequestReviewMarkStore Store() => new(new Contexts(this._dbOptions));

    private async Task<(Guid ClientId, Guid ConnectionId)> ClientAsync()
    {
        var clientId = Guid.NewGuid();
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            db.Clients.Add(
                new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        return await this.ConnectionAsync(clientId);
    }

    private async Task<(Guid ClientId, Guid ConnectionId)> ConnectionAsync(Guid clientId)
    {
        var connectionId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId,
                ClientId = clientId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = Host,
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = $"Forgejo {connectionId:N}",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return (clientId, connectionId);
    }

    private async Task<Guid> UserAsync()
    {
        var userId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.AppUsers.Add(new AppUserRecord { Id = userId, Username = $"user-{userId:N}", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return userId;
    }

    private async Task<Guid> SourceAsync(Guid clientId, Guid connectionId, string host, string repositoryId)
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
                HostBaseUrl = host,
                ProviderScopePath = host,
                ProviderProjectKey = "acme",
                RepositoryId = repositoryId,
                RepositoryOwner = "acme",
                RepositoryPath = "acme/shop",
                RepositoryName = "shop",
                OwnerDisplayName = "acme",
                DisplayPath = "acme/shop",
                NextRefreshAt = DateTimeOffset.UtcNow.AddMinutes(5),
            });
        await db.SaveChangesAsync();
        return sourceId;
    }

    private async Task EntryAsync(Guid sourceId, int number, CodeReviewState state, DateTimeOffset? closedAt)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.PullRequestIndexEntries.Add(
            new PullRequestIndexEntryRecord
            {
                SourceId = sourceId,
                Number = number,
                ExternalId = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Title = $"Pull request {number}",
                State = state,
                CreatedAt = Now.AddDays(-60),
                UpdatedAt = closedAt ?? Now,
                ClosedAt = closedAt,
            });
        await db.SaveChangesAsync();
    }

    private sealed class Contexts(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }
}
