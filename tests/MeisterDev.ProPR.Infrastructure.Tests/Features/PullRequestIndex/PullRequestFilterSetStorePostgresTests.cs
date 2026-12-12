// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestIndex;

/// <summary>
///     The store of the filter sets of the Pull Requests tab against PostgreSQL: the sets per user, the unique name, the
///     limit per user, and the cascade from the user and the client. Every test works with its own users and client.
/// </summary>
[Collection("PostgresIntegration3")]
public sealed class PullRequestFilterSetStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
    private static readonly PullRequestFilterSetFilters Empty = new(null, null, null, null, null, null, null, null, null, null);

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

    [Fact]
    public async Task KeepsTheSetsPerUser_WithTheirFilters_OrderedByName()
    {
        var alice = await this.UserAsync();
        var bob = await this.UserAsync();
        var clientId = await this.ClientAsync();
        var store = this.Store();
        var filters = Empty with
        {
            ClientId = clientId,
            States = [CodeReviewState.Open, CodeReviewState.Merged],
            Provider = ScmProvider.AzureDevOps,
            Vote = PullRequestVoteSummary.ChangesRequested,
            AreaPath = @"Shop\Payments",
            Team = "team-payments",
        };

        var (change, created) = await store.CreateAsync(alice, "Payments", filters, Now, default);
        await store.CreateAsync(alice, "Api", Empty, Now, default);
        await store.CreateAsync(bob, "Payments", Empty, Now, default);

        Assert.Equal(PullRequestFilterSetChange.Stored, change);
        var sets = await store.ListAsync(alice, default);
        Assert.Equal(new[] { "Api", "Payments" }, sets.Select(set => set.Name));
        var payments = sets[1];
        Assert.Equal(created!.Id, payments.Id);
        Assert.Equal(filters, payments.Filters with { States = filters.States });
        Assert.Equal(filters.States, payments.Filters.States);
        Assert.Equal(Now, payments.CreatedAt);
        Assert.Equal(Empty, Assert.Single(await store.ListAsync(bob, default)).Filters);
    }

    [Fact]
    public async Task ReadsSeveralRepositoriesAndAuthors_AndASetThatWasStoredWithOneOfEach()
    {
        var alice = await this.UserAsync();
        var store = this.Store();
        await store.CreateAsync(alice, "Several", Empty with { Repositories = ["acme/shop", "acme/billing"], Authors = ["bob", "carol"] }, Now, default);
        var (_, single) = await store.CreateAsync(alice, "Single", Empty, Now, default);
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            var record = await db.PullRequestFilterSets.SingleAsync(set => set.Id == single!.Id);
            record.Filters = """{"repository":"acme/shop","author":"bob","states":["merged"]}""";
            await db.SaveChangesAsync();
        }

        var sets = await store.ListAsync(alice, default);

        Assert.Equal(new[] { "acme/shop", "acme/billing" }, sets[0].Filters.Repositories);
        Assert.Equal(new[] { "bob", "carol" }, sets[0].Filters.Authors);
        Assert.Equal(new[] { "acme/shop" }, sets[1].Filters.Repositories);
        Assert.Equal(new[] { "bob" }, sets[1].Filters.Authors);
        Assert.Equal(new[] { CodeReviewState.Merged }, sets[1].Filters.States);
    }

    [Fact]
    public async Task RefusesASecondSetWithTheSameNameIgnoringCase_AndMoreSetsThanTheLimit()
    {
        var alice = await this.UserAsync();
        var store = this.Store();
        var (_, first) = await store.CreateAsync(alice, "Mine", Empty, Now, default);
        var (_, second) = await store.CreateAsync(alice, "Other", Empty, Now, default);

        Assert.Equal(PullRequestFilterSetChange.NameTaken, (await store.CreateAsync(alice, "MINE", Empty, Now, default)).Change);
        Assert.Equal(PullRequestFilterSetChange.NameTaken, (await store.UpdateAsync(alice, second!.Id, "mine", Empty, Now, default)).Change);
        var (renamed, set) = await store.UpdateAsync(alice, first!.Id, "MINE", Empty with { Search = "fix" }, Now.AddMinutes(1), default);
        Assert.Equal(PullRequestFilterSetChange.Stored, renamed);
        Assert.Equal("MINE", set!.Name);
        Assert.Equal(Now.AddMinutes(1), set.UpdatedAt);

        for (var index = 2; index < PullRequestFilterSets.MaxSetsPerUser; index++)
        {
            Assert.Equal(PullRequestFilterSetChange.Stored, (await store.CreateAsync(alice, $"Set {index}", Empty, Now, default)).Change);
        }

        Assert.Equal(PullRequestFilterSetChange.TooMany, (await store.CreateAsync(alice, "One more", Empty, Now, default)).Change);
        Assert.Equal(PullRequestFilterSets.MaxSetsPerUser, (await store.ListAsync(alice, default)).Count);
    }

    [Fact]
    public async Task ChangesAndDeletesOnlyTheSetsOfTheUser()
    {
        var alice = await this.UserAsync();
        var bob = await this.UserAsync();
        var store = this.Store();
        var (_, set) = await store.CreateAsync(alice, "Mine", Empty, Now, default);

        Assert.Equal(PullRequestFilterSetChange.NotFound, (await store.UpdateAsync(bob, set!.Id, "Taken", Empty, Now, default)).Change);
        Assert.False(await store.DeleteAsync(bob, set.Id, default));
        Assert.True(await store.DeleteAsync(alice, set.Id, default));
        Assert.Empty(await store.ListAsync(alice, default));
    }

    [Fact]
    public async Task TheSetsGoWithTheirUser_AndASetThatNamesAClientGoesWithTheClient()
    {
        var alice = await this.UserAsync();
        var bob = await this.UserAsync();
        var clientId = await this.ClientAsync();
        var store = this.Store();
        await store.CreateAsync(alice, "Client", Empty with { ClientId = clientId }, Now, default);
        await store.CreateAsync(alice, "Everything", Empty, Now, default);
        await store.CreateAsync(bob, "Bob", Empty, Now, default);

        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            await db.Clients.Where(client => client.Id == clientId).ExecuteDeleteAsync();
            await db.AppUsers.Where(user => user.Id == bob).ExecuteDeleteAsync();
        }

        Assert.Equal("Everything", Assert.Single(await store.ListAsync(alice, default)).Name);
        Assert.Empty(await store.ListAsync(bob, default));
    }

    private PullRequestFilterSetStore Store() => new(new ContextFactory(this._dbOptions));

    private async Task<Guid> ClientAsync()
    {
        var clientId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Clients.Add(
            new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return clientId;
    }

    private async Task<Guid> UserAsync()
    {
        var userId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.AppUsers.Add(new AppUserRecord { Id = userId, Username = $"user-{userId:N}", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return userId;
    }

    private sealed class ContextFactory(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }
}
