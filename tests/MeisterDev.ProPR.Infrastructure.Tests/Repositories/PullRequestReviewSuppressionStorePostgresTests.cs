// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories;

[Collection("PostgresIntegration2")]
public sealed class PullRequestReviewSuppressionStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private static readonly DateTimeOffset StoppedAt = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private Guid _tenantId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;

        this._tenantId = Guid.NewGuid();
        await using var db = this.NewContext();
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
    public async Task Suppress_IsReadBackWithCoordinatesThatDifferInCaseAndTrailingSlash()
    {
        var clientId = await this.SeedClientAsync();
        var userId = Guid.NewGuid();
        var store = this.Store();

        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), "head-1", userId, StoppedAt));

        var read = await store.GetAsync(new PullRequestReviewSuppressionKey(clientId, "HTTPS://DEV.AZURE.COM/ORG", "Project", "REPO-1", 42));
        Assert.NotNull(read);
        Assert.Equal("head-1", read.HeadSha);
        Assert.Equal(userId, read.SuppressedByUserId);
        Assert.Equal(StoppedAt, read.SuppressedAt);
        Assert.Null(await store.GetAsync(Key(clientId) with { PullRequestId = 43 }));
    }

    [Fact]
    public async Task Suppress_ASecondStopReplacesTheHeadOfTheFirst()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();

        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), "head-1", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), "head-2", null, StoppedAt.AddMinutes(5)));

        var listed = Assert.Single(await store.ListAsync([clientId]));
        Assert.Equal("head-2", listed.HeadSha);
        Assert.Equal(StoppedAt.AddMinutes(5), listed.SuppressedAt);
    }

    [Fact]
    public async Task ClearIfUnchanged_KeepsASuppressionWithAnotherHead()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), "head-2", null, StoppedAt));
        var read = (await store.GetAsync(Key(clientId)))!;

        Assert.False(await store.ClearIfUnchangedAsync(read with { HeadSha = "head-1" }));
        Assert.NotNull(await store.GetAsync(Key(clientId)));

        Assert.True(await store.ClearIfUnchangedAsync(read));
        Assert.Null(await store.GetAsync(Key(clientId)));
    }

    // A user stops the pull request again at the same head after a pass read the first suppression. The pass must not
    // remove the second one.
    [Fact]
    public async Task ClearIfUnchanged_KeepsASecondStopAtTheSameHead()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), "head-1", null, StoppedAt));
        var read = (await store.GetAsync(Key(clientId)))!;
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), "head-1", null, StoppedAt.AddMinutes(5)));

        Assert.False(await store.ClearIfUnchangedAsync(read));

        var kept = await store.GetAsync(Key(clientId));
        Assert.NotNull(kept);
        Assert.Equal(StoppedAt.AddMinutes(5), kept.SuppressedAt);
    }

    [Fact]
    public async Task RecordHead_FillsTheHeadOfTheSuppressionThatWasRead()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), null, null, StoppedAt));
        var read = (await store.GetAsync(Key(clientId)))!;

        Assert.True(await store.RecordHeadAsync(read, "head-1"));

        Assert.Equal("head-1", (await store.GetAsync(Key(clientId)))!.HeadSha);
        Assert.False(await store.RecordHeadAsync(read, "head-2"));
        Assert.Equal("head-1", (await store.GetAsync(Key(clientId)))!.HeadSha);
    }

    [Fact]
    public async Task RecordHead_LeavesASecondStopAsItIs()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), null, null, StoppedAt));
        var read = (await store.GetAsync(Key(clientId)))!;
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), null, null, StoppedAt.AddMinutes(5)));

        Assert.False(await store.RecordHeadAsync(read, "head-1"));

        Assert.Null((await store.GetAsync(Key(clientId)))!.HeadSha);
    }

    [Fact]
    public async Task Clear_RemovesTheSuppressionOfThatPullRequestOnly()
    {
        var clientId = await this.SeedClientAsync();
        var otherClientId = await this.SeedClientAsync();
        var store = this.Store();
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId), null, null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(clientId) with { PullRequestId = 43 }, null, null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(Key(otherClientId), null, null, StoppedAt));

        Assert.True(await store.ClearAsync(Key(clientId) with { ProviderScopePath = "https://dev.azure.com/org/" }));

        Assert.Equal(43, Assert.Single(await store.ListAsync([clientId])).Key.PullRequestId);
        Assert.Single(await store.ListAsync([otherClientId]));
    }

    // A crawl configuration can record the project of an Azure DevOps repository by its identifier where the stop
    // recorded its name, and the scope in another case and with a trailing slash. A start ends the suppressions of every
    // spelling of the project on the scope of the request. A suppression in another organization, on another host, of
    // another pull request or of another client stays.
    [Fact]
    public async Task ClearPullRequest_WithTheProviderIdentifier_RemovesEverySpellingOfTheProjectOnTheScope()
    {
        const string repositoryId = "7f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        var clientId = await this.SeedClientAsync();
        var otherClientId = await this.SeedClientAsync();
        var store = this.Store();
        var key = new PullRequestReviewSuppressionKey(clientId, "https://dev.azure.com/org", "project", repositoryId, 42);
        await store.SuppressAsync(new PullRequestReviewSuppression(key, "head-1", null, StoppedAt));
        await store.SuppressAsync(
            new PullRequestReviewSuppression(
                key with { ProviderScopePath = "HTTPS://DEV.AZURE.COM/Org/", ProviderProjectKey = "6a2b9c1d-project-id" }, "head-1", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(key with { PullRequestId = 43 }, "head-1", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(key with { ProviderScopePath = "https://dev.azure.com/other" }, "head-1", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(key with { ProviderScopePath = "https://ado.example.com/org" }, "head-1", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(key with { ClientId = otherClientId }, "head-1", null, StoppedAt));

        Assert.Equal(2, await store.ClearPullRequestAsync(key with { RepositoryId = repositoryId.ToUpperInvariant() }));

        var remaining = await store.ListAsync([clientId]);
        Assert.Equal(
            ["ado.example.com/org|42", "dev.azure.com/org|43", "dev.azure.com/other|42"],
            remaining.Select(suppression => $"{suppression.Key.ProviderScopePath.Replace("https://", string.Empty)}|{suppression.Key.PullRequestId}")
                .Order(StringComparer.Ordinal)
                .ToList());
        Assert.Single(await store.ListAsync([otherClientId]));
    }

    // Two Forgejo hosts can both have a repository with the identifier 7 and a pull request 42. A start on one host ends
    // the suppression on that host, in any spelling of its address, and keeps the one on the other host.
    [Fact]
    public async Task ClearPullRequest_OnTwoHosts_KeepsTheSuppressionOnTheOtherHost()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();
        var first = new PullRequestReviewSuppressionKey(clientId, "https://git-a.example.com", "acme", "7", 42);
        var second = first with { ProviderScopePath = "https://git-b.example.com" };
        await store.SuppressAsync(new PullRequestReviewSuppression(first, "head-a", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(second, "head-b", null, StoppedAt));

        Assert.Equal(1, await store.ClearPullRequestAsync(first with { ProviderScopePath = "HTTPS://GIT-A.EXAMPLE.COM/" }));

        Assert.Equal("https://git-b.example.com", Assert.Single(await store.ListAsync([clientId])).Key.ProviderScopePath);
    }

    // A numeric repository coordinate can be a provider identifier or a bare repository name that two projects of one
    // scope both use, so the start in one project ends the pause of that project alone.
    [Fact]
    public async Task ClearPullRequest_WithANumericRepositoryId_RemovesOnlyTheSuppressionOfTheSameProject()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();
        var acme = new PullRequestReviewSuppressionKey(clientId, "https://git.example.com", "acme", "12345", 42);
        var other = acme with { ProviderProjectKey = "other" };
        await store.SuppressAsync(new PullRequestReviewSuppression(acme, "head-1", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(other, "head-1", null, StoppedAt));

        Assert.Equal(1, await store.ClearPullRequestAsync(acme with { ProviderProjectKey = "Acme" }));

        Assert.Equal("other", Assert.Single(await store.ListAsync([clientId])).Key.ProviderProjectKey);
    }

    // A request to the API can name a repository by its bare name, which two owners on one host can both use. Such a
    // repository coordinate is compared together with the owner.
    [Fact]
    public async Task ClearPullRequest_WithABareRepositoryName_RemovesOnlyTheSuppressionOfTheSameOwner()
    {
        var clientId = await this.SeedClientAsync();
        var store = this.Store();
        var acme = new PullRequestReviewSuppressionKey(clientId, "https://github.com", "acme", "shop", 42);
        var other = acme with { ProviderProjectKey = "other" };
        await store.SuppressAsync(new PullRequestReviewSuppression(acme, "head-1", null, StoppedAt));
        await store.SuppressAsync(new PullRequestReviewSuppression(other, "head-1", null, StoppedAt));

        Assert.Equal(1, await store.ClearPullRequestAsync(acme with { ProviderProjectKey = "ACME", RepositoryId = "Shop" }));

        Assert.Equal("other", Assert.Single(await store.ListAsync([clientId])).Key.ProviderProjectKey);
    }

    private static PullRequestReviewSuppressionKey Key(Guid clientId) => new(clientId, "https://dev.azure.com/org", "project", "repo-1", 42);

    private PullRequestReviewSuppressionStore Store() => new(new ContextFactory(this._dbOptions));

    private MeisterProPRDbContext NewContext() => new(this._dbOptions);

    private async Task<Guid> SeedClientAsync()
    {
        var clientId = Guid.NewGuid();
        await using var db = this.NewContext();
        db.Clients.Add(
            new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return clientId;
    }

    private sealed class ContextFactory(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }
}
