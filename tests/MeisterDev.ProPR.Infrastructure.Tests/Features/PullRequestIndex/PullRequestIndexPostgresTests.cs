// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestIndex;

[Collection("PostgresIntegration3")]
public sealed class PullRequestIndexPostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeIndexProvider _provider = new();
    private readonly FakeClassifier _classifier = new();
    private readonly PullRequestIndexRefreshQueue _queue = new();
    private readonly PullRequestIndexOptions _options = new();
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private string _host = null!;
    private Guid _tenantId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;

        // Every test works with its own host and its own clients, so rows of other tests never match.
        this._host = $"https://git-{Guid.NewGuid():N}.example.com";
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
    public async Task FirstRefresh_ReadsThePullRequestsChangedWithinTheHistoryInEveryState_AndReadsDetailsOfOpenOnes()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, now.AddDays(-90), "a1"),
            Item(2, CodeReviewState.Merged, now.AddDays(-10), "b1"),
            Item(3, CodeReviewState.Closed, now.AddDays(-60), "c1"),
            Item(4, CodeReviewState.Draft, now.AddHours(-1), "d1"),
            Item(5, CodeReviewState.Open, now.AddDays(-20), "e1"),
        ]);
        this._provider.Details[4] = new PullRequestIndexDetails(
            PullRequestBuildStatus.Failed,
            [new PullRequestIndexReviewer(new PullRequestIndexPerson("bob", "Bob"), PullRequestVote.ChangesRequested, false)]);

        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        await refresher.RefreshSourceAsync(source.Id, default);

        var rows = await this.RowsAsync(clientId);
        Assert.Equal(new[] { 4, 2, 5 }, rows.Select(row => row.Entry.Item.Number));
        Assert.Equal(new[] { 4, 5 }, this._provider.DetailReads.Order());
        var draft = rows.Single(row => row.Entry.Item.Number == 4).Entry;
        Assert.Equal(PullRequestBuildStatus.Failed, draft.BuildStatus);
        Assert.Equal(PullRequestVote.ChangesRequested, Assert.Single(draft.Reviewers).Vote);
        Assert.Equal("d1", draft.DetailsHeadSha);
        Assert.Contains(this._provider.Queries, query => query.OpenOnly);
        Assert.Contains(this._provider.Queries, query => !query.OpenOnly && query.UpdatedSince == now - this._options.History);
    }

    // Azure DevOps lists every active pull request, also one that nobody touched for months. An open pull request that
    // last changed before the history window gets no read of its build status and votes, and the refresh removes the
    // stored copy.
    [Fact]
    public async Task LaterRefresh_IgnoresAnOpenPullRequestThatLastChangedBeforeTheHistory_AndRemovesItsStoredCopy()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var start = this._clock.GetUtcNow();
        this._provider.ListsEveryOpenPullRequest = true;
        this._provider.Items.AddRange([Item(1, CodeReviewState.Open, start.AddDays(-1), "a1"), Item(2, CodeReviewState.Open, start.AddDays(-1), "b1")]);
        await this.RefreshAsync(clientId, connectionId);
        Assert.Equal(new[] { 1, 2 }, this._provider.DetailReads.Order());

        this._clock.Advance(this._options.History);
        this._provider.Items[1] = Item(2, CodeReviewState.Open, this._clock.GetUtcNow().AddHours(-1), "b2");
        this._provider.DetailReads.Clear();
        await this.Refresher(this.Enumerator(clientId, connectionId, "shop"))
            .RefreshSourceAsync(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id, default);

        Assert.Equal([2], this._provider.DetailReads);
        Assert.Equal([2], (await this.RowsAsync(clientId)).Select(row => row.Entry.Item.Number));
    }

    [Fact]
    public async Task LaterRefresh_ReadsChangesSinceTheWatermark_AndReadsDetailsOnlyForChangedPullRequests()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange([Item(1, CodeReviewState.Open, now.AddDays(-2), "a1"), Item(2, CodeReviewState.Open, now.AddHours(-3), "b1")]);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        this._provider.Queries.Clear();
        this._provider.DetailReads.Clear();

        this._clock.Advance(TimeSpan.FromMinutes(3));
        var later = this._clock.GetUtcNow();
        this._provider.Items[1] = Item(2, CodeReviewState.Open, later.AddMinutes(-1), "b2");
        this._provider.Items.Add(Item(3, CodeReviewState.Open, later, "c1"));
        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.All(this._provider.Queries, query => Assert.False(query.OpenOnly));
        Assert.All(this._provider.Queries, query => Assert.Equal(now.AddHours(-3), query.UpdatedSince));
        Assert.Equal(new[] { 2, 3 }, this._provider.DetailReads.Order());
        var rows = await this.RowsAsync(clientId);
        Assert.Equal("b2", rows.Single(row => row.Entry.Item.Number == 2).Entry.DetailsHeadSha);
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public async Task LaterRefresh_KeepsAnOpenPullRequestOlderThanTheWatermark_AndReadsItsDetailsWhenItsHeadChanged()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.ListsEveryOpenPullRequest = true;
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, now.AddDays(-20), "a1"),
            Item(2, CodeReviewState.Open, now.AddHours(-3), "b1"),
            Item(3, CodeReviewState.Merged, now.AddDays(-5), "c1"),
        ]);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        this._provider.DetailReads.Clear();

        this._clock.Advance(TimeSpan.FromMinutes(3));
        this._provider.Items[0] = Item(1, CodeReviewState.Open, now.AddDays(-20), "a2");
        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.Equal(new[] { 1 }, this._provider.DetailReads);
        var rows = await this.RowsAsync(clientId);
        Assert.Equal("a2", rows.Single(row => row.Entry.Item.Number == 1).Entry.Item.HeadSha);
        Assert.Equal("a2", rows.Single(row => row.Entry.Item.Number == 1).Entry.DetailsHeadSha);
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(row => row.Entry.Item.Number).Order());
    }

    [Fact]
    public async Task LaterRefresh_ReadsTheBuildAgainOfARecentlyChangedPullRequestWithoutABuild()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, now.AddMinutes(-5), "a1"),
            Item(2, CodeReviewState.Open, now.AddHours(-2), "b1"),
        ]);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        this._provider.DetailReads.Clear();

        this._clock.Advance(TimeSpan.FromMinutes(3));
        this._provider.Details[1] = new PullRequestIndexDetails(PullRequestBuildStatus.Pending, []);
        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.Equal(new[] { 1 }, this._provider.DetailReads);
        var rows = await this.RowsAsync(clientId);
        Assert.Equal(PullRequestBuildStatus.Pending, rows.Single(row => row.Entry.Item.Number == 1).Entry.BuildStatus);

        this._provider.DetailReads.Clear();
        this._clock.Advance(TimeSpan.FromMinutes(40));
        this._provider.Details[1] = new PullRequestIndexDetails(PullRequestBuildStatus.Succeeded, []);
        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.Equal(new[] { 1 }, this._provider.DetailReads);
    }

    [Fact]
    public async Task Refresh_IsSkippedWithinTheInterval_AndAForcedRefreshIsRefusedForThirtySeconds()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        this._provider.Items.Add(Item(1, CodeReviewState.Open, this._clock.GetUtcNow().AddHours(-1), "a1"));
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        this._provider.Queries.Clear();

        this._clock.Advance(TimeSpan.FromMinutes(1));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Empty(this._provider.Queries);

        Assert.True(await this.Store().TryForceAsync(clientId, this._clock.GetUtcNow(), this._options.ForcedRefreshInterval, default));
        Assert.False(await this.Store().TryForceAsync(clientId, this._clock.GetUtcNow().AddSeconds(10), this._options.ForcedRefreshInterval, default));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Single(this._provider.Queries);
        this._clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(await this.Store().TryForceAsync(clientId, this._clock.GetUtcNow(), this._options.ForcedRefreshInterval, default));
    }

    // The provider counts the requests of the account of a connection. After a throttle refusal the refresh makes no
    // further request, and no repository of the connection is refreshed before the wait time of the Retry-After header,
    // also not by a forced refresh.
    [Fact]
    public async Task AThrottleRefusal_StopsTheRefresh_AndHoldsBackEveryRepositoryOfTheConnectionUntilTheRetryAfterTime()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"), Item(2, CodeReviewState.Open, now.AddHours(-2), "b1"),
            Item(3, CodeReviewState.Open, now.AddHours(-3), "c1"),
        ]);
        this._provider.DetailsRefusal = new ScmRequestsThrottledException(TimeSpan.FromMinutes(10));
        var enumerator = Substitute.For<IPullRequestIndexRepositoryEnumerator>();
        enumerator.ListAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(new PullRequestIndexEnumeration([this.Repository(connectionId, "shop"), this.Repository(connectionId, "billing")], null));
        var refresher = this.Refresher(enumerator, classify: true);
        await refresher.RefreshClientAsync(clientId, default);
        var sources = await this.Store().ListSourcesAsync([clientId], default);
        var shop = sources.Single(source => source.RepositoryName == "shop");
        var billing = sources.Single(source => source.RepositoryName == "billing");

        await refresher.RefreshSourceAsync(shop.Id, default);

        Assert.Single(this._provider.DetailReads);
        Assert.Empty(this._classifier.LinkReads);
        var stored = Assert.Single((await this.Store().ListSourcesAsync([clientId], default)).Where(source => source.Id == shop.Id));
        Assert.Contains("ProPR reads the repositories of this connection again after", stored.DetailsFailure, StringComparison.Ordinal);
        Assert.Equal(3, (await this.RowsAsync(clientId)).Count);

        this._provider.Queries.Clear();
        this._provider.DetailsRefusal = null;
        Assert.True(await this.Store().TryForceAsync(clientId, this._clock.GetUtcNow(), this._options.ForcedRefreshInterval, default));
        await refresher.RefreshSourceAsync(billing.Id, default);
        await refresher.RefreshSourceAsync(shop.Id, default);
        Assert.Empty(this._provider.Queries);

        this._clock.Advance(TimeSpan.FromMinutes(9));
        await refresher.RefreshSourceAsync(billing.Id, default);
        Assert.Empty(this._provider.Queries);

        this._clock.Advance(TimeSpan.FromMinutes(1));
        await refresher.RefreshSourceAsync(billing.Id, default);
        Assert.NotEmpty(this._provider.Queries);
    }

    // A refusal without a Retry-After header, here an HTTP 429 while the list is read, holds the connection back for the
    // configured delay of five minutes.
    [Fact]
    public async Task AThrottleRefusalWithoutAWaitTime_HoldsBackTheConnectionForTheConfiguredDelay()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        this._provider.Items.Add(Item(1, CodeReviewState.Open, this._clock.GetUtcNow().AddHours(-1), "a1"));
        this._provider.DuringList = () => throw new HttpRequestException("Too many requests.", null, HttpStatusCode.TooManyRequests);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;

        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.Single(this._provider.Queries);
        Assert.Empty(this._provider.DetailReads);
        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.StartsWith("The provider limited the rate of requests.", source.LastFailure, StringComparison.Ordinal);
        Assert.Null(source.Watermark);

        this._provider.DuringList = null;
        this._provider.Queries.Clear();
        this._clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.True(await this.Store().TryForceAsync(clientId, this._clock.GetUtcNow(), this._options.ForcedRefreshInterval, default));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Empty(this._provider.Queries);

        this._clock.Advance(TimeSpan.FromSeconds(1));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.NotEmpty(this._provider.Queries);
        Assert.Equal(1, Assert.Single(await this.RowsAsync(clientId)).Entry.Item.Number);
    }

    [Fact]
    public async Task SourceLease_IsHeldByOneOwnerUntilItExpires()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        await this.Refresher(this.Enumerator(clientId, connectionId, "shop")).RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        var now = this._clock.GetUtcNow();

        Assert.NotNull(await this.Store().TryLeaseSourceAsync(sourceId, Guid.NewGuid(), now, now.AddMinutes(3), default));
        Assert.Null(await this.Store().TryLeaseSourceAsync(sourceId, Guid.NewGuid(), now.AddMinutes(1), now.AddMinutes(4), default));
        Assert.NotNull(await this.Store().TryLeaseSourceAsync(sourceId, Guid.NewGuid(), now.AddMinutes(3), now.AddMinutes(6), default));
    }

    [Fact]
    public async Task Enumeration_RemovesRepositoriesNoLongerFound_UnlessItFailed()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var enumerator = Substitute.For<IPullRequestIndexRepositoryEnumerator>();
        enumerator.ListAsync(clientId, Arg.Any<CancellationToken>()).Returns(
            new PullRequestIndexEnumeration([this.Repository(connectionId, "shop"), this.Repository(connectionId, "billing")], null),
            new PullRequestIndexEnumeration([this.Repository(connectionId, "shop")], "The repositories of Acme could not be listed."),
            new PullRequestIndexEnumeration([this.Repository(connectionId, "shop")], null));
        var refresher = this.Refresher(enumerator);

        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal(2, (await this.Store().ListSourcesAsync([clientId], default)).Count);

        this._clock.Advance(this._options.RepositoryRefreshInterval);
        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal(2, (await this.Store().ListSourcesAsync([clientId], default)).Count);
        Assert.Equal("The repositories of Acme could not be listed.", Assert.Single(await this.Store().GetClientStatesAsync([clientId], default)).LastFailure);

        this._clock.Advance(this._options.RepositoryRefreshInterval);
        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal("acme/shop", Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).RepositoryPath);
    }

    // The enumeration reads the selection of the pull request list. A repository that an administrator removes from the
    // selection loses its source at the next enumeration, which the change of the selection makes due at once.
    [Fact]
    public async Task Enumeration_ListsOnlyTheSelectedRepositories_AndARepositoryRemovedFromTheSelectionLosesItsSource()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var scopeId = Guid.NewGuid();
        await using (var db = this.NewContext())
        {
            db.ClientScmScopes.Add(
                new ClientScmScopeRecord
                {
                    Id = scopeId, ClientId = clientId, ConnectionId = connectionId, ScopeType = "organization", ExternalScopeId = "acme",
                    ScopePath = "acme", DisplayName = "acme", IsEnabled = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetByClientIdAsync(clientId, Arg.Any<CancellationToken>()).Returns(
        [
            new ClientScmConnectionDto(
                connectionId, clientId, ScmProvider.Forgejo, this._host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Forgejo", true, "verified",
                null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        ]);
        var scopes = Substitute.For<IClientScmScopeRepository>();
        scopes.GetByConnectionIdAsync(clientId, connectionId, Arg.Any<CancellationToken>()).Returns(
        [
            new ClientScmScopeDto(
                scopeId, clientId, connectionId, "organization", "acme", "acme", "acme", "verified", true, null, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow)
        ]);
        var registry = Substitute.For<IScmProviderRegistry>();
        registry.IsRegistered(ScmProvider.Forgejo).Returns(true);
        var selections = new PullRequestListRepositoryStore(new ContextFactory(this._dbOptions));
        var refresher = this.Refresher(new PullRequestIndexRepositoryEnumerator(connections, scopes, registry, selections));

        await refresher.RefreshClientAsync(clientId, default);
        Assert.Empty(await this.Store().ListSourcesAsync([clientId], default));

        await selections.ReplaceAsync(
            clientId, scopeId, "acme", [this.Selected(scopeId, "shop"), this.Selected(scopeId, "billing")], this._clock.GetUtcNow(), default);
        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal(
            new[] { "acme/billing", "acme/shop" },
            (await this.Store().ListSourcesAsync([clientId], default)).Select(source => source.RepositoryPath).Order());

        this._clock.Advance(TimeSpan.FromMinutes(1));
        await selections.ReplaceAsync(clientId, scopeId, "acme", [this.Selected(scopeId, "shop")], this._clock.GetUtcNow(), default);
        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal("acme/shop", Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).RepositoryPath);
        registry.DidNotReceive().GetRepositoryDiscoveryProvider(Arg.Any<ScmProvider>());
    }

    // The scopes that listed a repository decide at request time whether the index still covers it. A complete
    // enumeration replaces them, and an enumeration with a failure adds the scopes it found to the stored ones.
    [Fact]
    public async Task Enumeration_StoresTheScopesThatListedARepository_AndAFailedOneKeepsTheStoredScopes()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var (first, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var enumerator = Substitute.For<IPullRequestIndexRepositoryEnumerator>();
        enumerator.ListAsync(clientId, Arg.Any<CancellationToken>()).Returns(
            new PullRequestIndexEnumeration([this.Repository(connectionId, "shop") with { ScopeIds = [first, second] }], null),
            new PullRequestIndexEnumeration(
                [this.Repository(connectionId, "shop") with { ScopeIds = [third] }], "The repositories of Acme could not be listed."),
            new PullRequestIndexEnumeration([this.Repository(connectionId, "shop") with { ScopeIds = [second] }], null));
        var refresher = this.Refresher(enumerator);

        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal(new[] { first, second }.Order(), await this.ScopeIdsAsync(clientId));

        this._clock.Advance(this._options.RepositoryRefreshInterval);
        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal(new[] { first, second, third }.Order(), await this.ScopeIdsAsync(clientId));

        this._clock.Advance(this._options.RepositoryRefreshInterval);
        await refresher.RefreshClientAsync(clientId, default);
        Assert.Equal([second], await this.ScopeIdsAsync(clientId));
    }

    [Fact]
    public async Task List_ShowsAPullRequestThatTwoClientsReachOnce_WithBothClients()
    {
        var (first, firstConnection) = await this.SeedClientAsync("Alpha");
        var (second, secondConnection) = await this.SeedClientAsync("Beta");
        this._provider.Items.Add(Item(7, CodeReviewState.Open, this._clock.GetUtcNow().AddMinutes(-5), "a1"));
        foreach (var (clientId, connectionId) in new[] { (first, firstConnection), (second, secondConnection) })
        {
            var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
            await refresher.RefreshClientAsync(clientId, default);
            await refresher.RefreshSourceAsync(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id, default);
        }

        var clients = Substitute.For<IClientAdminService>();
        clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { Client(first, "Alpha"), Client(second, "Beta") });
        var reviews = Substitute.For<IPullRequestReviewLookup>();
        reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        reviews.GetActiveAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        var service = new PullRequestHubService(
            this.Store(), reviews, clients, this._queue, Microsoft.Extensions.Options.Options.Create(this._options), this._clock,
            new PullRequestListRepositoryStore(new ContextFactory(this._dbOptions)));

        var list = await service.ListAsync(
            PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [first] = ClientRole.ClientUser, [second] = ClientRole.ClientViewer }),
            new PullRequestHubQuery(null, null, null, null, null, null, null, null, 100),
            default);

        var item = Assert.Single(list.Items);
        Assert.Equal(new[] { "Alpha", "Beta" }, item.Clients.Select(client => client.ClientName));
        Assert.Equal(new ClientRole?[] { ClientRole.ClientUser, ClientRole.ClientViewer }, item.Clients.Select(client => client.Role));
        Assert.Equal(2, list.Clients.Count);
    }

    [Fact]
    public async Task ChangedPullRequestsBeyondTheDetailLimit_AndFailedDetailReads_StayDueUntilARead_Succeeded()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        this._options.MaxDetailsPerRefresh = 2;
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"),
            Item(2, CodeReviewState.Open, now.AddHours(-2), "b1"),
            Item(3, CodeReviewState.Open, now.AddHours(-3), "c1"),
        ]);
        this._provider.FailingDetails.Add(1);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(new[] { 1, 2 }, this._provider.DetailReads.Order());

        var afterFirst = await this.Store().GetEntriesAsync(sourceId, [1, 2, 3], default);
        Assert.Null(afterFirst[1].DetailsAt);
        Assert.Equal(now, afterFirst[1].DetailsAttemptedAt);
        Assert.Equal(now.AddHours(-2), afterFirst[2].DetailsUpdatedAt);
        Assert.Equal(now, afterFirst[2].DetailsAt);
        Assert.Null(afterFirst[3].DetailsAttemptedAt);

        // Nothing changes at the provider. The watermark has passed every pull request, and the one that did not fit
        // and the one whose read failed are read now.
        this._provider.DetailReads.Clear();
        this._provider.FailingDetails.Clear();
        this._clock.Advance(TimeSpan.FromMinutes(3));
        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.Equal(new[] { 1, 3 }, this._provider.DetailReads.Order());
        Assert.All((await this.Store().GetEntriesAsync(sourceId, [1, 2, 3], default)).Values, entry => Assert.NotNull(entry.DetailsAt));
    }

    [Fact]
    public async Task FailedReadsOfBuildStatusAndVotes_AreNotedOnTheRepository_WithoutHoldingTheWatermarkBack()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange([Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"), Item(2, CodeReviewState.Open, now.AddHours(-2), "b1")]);
        this._provider.FailingDetails.UnionWith([1, 2]);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;

        await refresher.RefreshSourceAsync(sourceId, default);

        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.Null(source.LastFailure);
        Assert.Equal("Build status and votes of 2 pull requests could not be read: The details of 1 could not be read.", source.DetailsFailure);
        Assert.Equal(now.AddHours(-1), source.Watermark);

        this._provider.FailingDetails.Clear();
        this._clock.Advance(TimeSpan.FromMinutes(3));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Null(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).DetailsFailure);
    }

    [Fact]
    public async Task AMovedHead_ShowsNoBuild_UntilAReadForTheNewHeadSucceeds()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"));
        this._provider.Details[1] = new PullRequestIndexDetails(PullRequestBuildStatus.Succeeded, []);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(PullRequestBuildStatus.Succeeded, (await this.Store().GetEntriesAsync(sourceId, [1], default))[1].BuildStatus);

        // A push moves the head, and the read of the new head fails.
        this._clock.Advance(TimeSpan.FromMinutes(3));
        this._provider.Items[0] = Item(1, CodeReviewState.Open, this._clock.GetUtcNow().AddMinutes(-1), "a2");
        this._provider.FailingDetails.Add(1);
        await refresher.RefreshSourceAsync(sourceId, default);

        var entry = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.Equal("a2", entry.Item.HeadSha);
        Assert.Equal(PullRequestBuildStatus.None, entry.BuildStatus);
        Assert.Equal("a1", entry.DetailsHeadSha);
    }

    [Fact]
    public async Task AnUpdateTimeAfterTheStartOfTheRefresh_MovesTheWatermarkNoFurtherThanTheStart()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(1, CodeReviewState.Open, now.AddDays(2), "a1"));
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;

        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.Equal(now, Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Watermark);
        Assert.Equal(now.AddDays(2), (await this.Store().GetEntriesAsync(sourceId, [1], default))[1].Item.UpdatedAt);
    }

    [Fact]
    public async Task ARepositoryWhoseOwnerTakesTheLengthOfAScopePath_IsStored()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var owner = string.Join('/', Enumerable.Repeat(new string('g', 99), 5));
        var repository = this.Repository(connectionId, "shop") with
        {
            RepositoryOwner = owner, OwnerDisplayName = owner, RepositoryPath = $"{owner}/shop", DisplayPath = $"{owner}/shop",
        };
        var enumerator = Substitute.For<IPullRequestIndexRepositoryEnumerator>();
        enumerator.ListAsync(clientId, Arg.Any<CancellationToken>()).Returns(new PullRequestIndexEnumeration([repository], null));

        await this.Refresher(enumerator).RefreshClientAsync(clientId, default);

        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.Equal(owner, source.RepositoryOwner);
        Assert.Equal(owner, source.OwnerDisplayName);
    }

    [Fact]
    public async Task Refresh_StoresWhenItFirstListedAHead_AndTheVoteSummary()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.ListsEveryOpenPullRequest = true;
        this._provider.Items.Add(Item(1, CodeReviewState.Open, now.AddDays(-20), "a1"));
        this._provider.Details[1] = new PullRequestIndexDetails(
            PullRequestBuildStatus.Succeeded,
            [new PullRequestIndexReviewer(new PullRequestIndexPerson("bob", "Bob"), PullRequestVote.ChangesRequested, false)]);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(now.AddDays(-20), (await this.Store().GetEntriesAsync(sourceId, [1], default))[1].HeadSeenAt);

        // A push that keeps the update time, as Azure DevOps reports it for an active pull request.
        this._clock.Advance(TimeSpan.FromMinutes(3));
        var pushedAt = this._clock.GetUtcNow();
        this._provider.Items[0] = Item(1, CodeReviewState.Open, now.AddDays(-20), "a2");
        await refresher.RefreshSourceAsync(sourceId, default);

        var entry = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.Equal(pushedAt, entry.HeadSeenAt);
        Assert.Equal("a2", entry.DetailsHeadSha);
        await using var db = this.NewContext();
        var record = await db.PullRequestIndexEntries.AsNoTracking().SingleAsync(candidate => candidate.SourceId == sourceId);
        Assert.Equal(PullRequestVoteSummary.ChangesRequested, record.VoteSummary);
    }

    [Fact]
    public async Task UpdateAfterAVote_WritesTheReviewersAndTheVoteSummary_AndLeavesTheHeadTheSourceAndTheDetailReadsAsTheyWere()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(1, CodeReviewState.Open, now.AddDays(-2), "a1"));
        this._provider.Details[1] = new PullRequestIndexDetails(
            PullRequestBuildStatus.Succeeded,
            [new PullRequestIndexReviewer(new PullRequestIndexPerson("bob", "Bob"), PullRequestVote.None, true)]);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        var sourceBefore = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        var entryBefore = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];

        var updated = await this.Store().UpdateVotesAfterActionAsync(
            sourceId,
            1,
            [
                new PullRequestIndexReviewer(new PullRequestIndexPerson("bob", "Bob"), PullRequestVote.None, true),
                new PullRequestIndexReviewer(new PullRequestIndexPerson("alice", "Alice"), PullRequestVote.Approved, false),
            ],
            default);
        var missing = await this.Store().UpdateVotesAfterActionAsync(sourceId, 2, [], default);

        Assert.True(updated);
        Assert.False(missing);
        var entry = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.Equal(
            [("bob", PullRequestVote.None, true), ("alice", PullRequestVote.Approved, false)],
            entry.Reviewers.Select(reviewer => (reviewer.Person.Login, reviewer.Vote, reviewer.IsRequired)));

        // The refresh keeps the head, the time when ProPR first saw it and the build status of that head together.
        Assert.Equal("a1", entry.Item.HeadSha);
        Assert.Equal(CodeReviewState.Open, entry.Item.State);
        Assert.Equal(entryBefore.HeadSeenAt, entry.HeadSeenAt);
        Assert.Equal(entryBefore.DetailsHeadSha, entry.DetailsHeadSha);
        Assert.Equal(entryBefore.DetailsAt, entry.DetailsAt);
        Assert.Equal(entryBefore.DetailsUpdatedAt, entry.DetailsUpdatedAt);
        Assert.Equal(PullRequestBuildStatus.Succeeded, entry.BuildStatus);
        Assert.Equal(entryBefore.Item.UpdatedAt, entry.Item.UpdatedAt);
        var sourceAfter = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.Equal(sourceBefore.Watermark, sourceAfter.Watermark);
        Assert.Equal(sourceBefore.NextRefreshAt, sourceAfter.NextRefreshAt);
        Assert.Equal(sourceBefore.LeaseUntil, sourceAfter.LeaseUntil);
        await using var db = this.NewContext();
        var record = await db.PullRequestIndexEntries.AsNoTracking().SingleAsync(candidate => candidate.SourceId == sourceId);
        Assert.Equal(PullRequestVoteSummary.Approved, record.VoteSummary);
    }

    // After a merge through the PR view, the list shows the pull request as merged at once. The next refresh that reads the
    // pull request replaces the state with the state that the provider reports.
    [Fact]
    public async Task UpdateAfterAMerge_WritesTheStateAndTheClosingTime_AndTheNextRefreshThatReadsThePullRequestOverwritesThem()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(1, CodeReviewState.Open, now.AddDays(-2), "a1"));
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        var sourceBefore = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        var mergedAt = now.AddMinutes(1);

        var updated = await this.Store().UpdateStateAfterActionAsync(sourceId, 1, CodeReviewState.Merged, null, mergedAt, default);
        var missing = await this.Store().UpdateStateAfterActionAsync(sourceId, 2, CodeReviewState.Merged, null, mergedAt, default);

        Assert.True(updated);
        Assert.False(missing);
        var entry = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.Equal(CodeReviewState.Merged, entry.Item.State);
        Assert.Equal(mergedAt, entry.Item.ClosedAt);
        Assert.Equal(mergedAt, entry.Item.UpdatedAt);
        Assert.Equal("a1", entry.Item.HeadSha);
        var sourceAfter = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.Equal(sourceBefore.Watermark, sourceAfter.Watermark);
        Assert.Equal(sourceBefore.NextRefreshAt, sourceAfter.NextRefreshAt);

        this._clock.Advance(TimeSpan.FromMinutes(3));
        var later = this._clock.GetUtcNow();
        this._provider.Items[0] = Item(1, CodeReviewState.Open, later.AddMinutes(-1), "a2");
        await refresher.RefreshSourceAsync(sourceId, default);

        var refreshed = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.Equal(CodeReviewState.Open, refreshed.Item.State);
        Assert.Null(refreshed.Item.ClosedAt);
        Assert.Equal(later.AddMinutes(-1), refreshed.Item.UpdatedAt);
    }

    // A close through the PR view sets the closing time, and a reopening clears it again.
    [Fact]
    public async Task UpdateAfterACloseAndAReopening_SetsAndClearsTheClosingTime()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(1, CodeReviewState.Open, now.AddDays(-2), "a1"));
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        var closedAt = now.AddMinutes(1);
        var reopenedAt = now.AddMinutes(2);

        Assert.True(await this.Store().UpdateStateAfterActionAsync(sourceId, 1, CodeReviewState.Closed, null, closedAt, default));
        var closed = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.True(await this.Store().UpdateStateAfterActionAsync(sourceId, 1, CodeReviewState.Open, null, reopenedAt, default));
        var reopened = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];

        Assert.Equal(CodeReviewState.Closed, closed.Item.State);
        Assert.Equal(closedAt, closed.Item.ClosedAt);
        Assert.Equal(CodeReviewState.Open, reopened.Item.State);
        Assert.Null(reopened.Item.ClosedAt);
        Assert.Equal(reopenedAt, reopened.Item.UpdatedAt);
        Assert.Equal("Pull request 1", reopened.Item.Title);
    }

    // Forgejo marks a draft by a prefix of the title, so the list takes the title that the provider answered to a change of
    // the draft state together with the state. A blank title keeps the stored title.
    [Fact]
    public async Task UpdateAfterADraftChange_WritesTheAnsweredTitleWithTheState()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(1, CodeReviewState.Draft, now.AddDays(-2), "a1", title: "WIP: Fix the login"));
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);

        Assert.True(await this.Store().UpdateStateAfterActionAsync(sourceId, 1, CodeReviewState.Open, "Fix the login", now.AddMinutes(1), default));
        var published = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.True(await this.Store().UpdateStateAfterActionAsync(sourceId, 1, CodeReviewState.Draft, "WIP: Fix the login", now.AddMinutes(2), default));
        var drafted = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        Assert.True(await this.Store().UpdateStateAfterActionAsync(sourceId, 1, CodeReviewState.Draft, " ", now.AddMinutes(3), default));
        var blank = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];
        var longTitle = "WIP: " + new string('x', 1100);
        Assert.True(await this.Store().UpdateStateAfterActionAsync(sourceId, 1, CodeReviewState.Draft, longTitle, now.AddMinutes(4), default));
        var limited = (await this.Store().GetEntriesAsync(sourceId, [1], default))[1];

        Assert.Equal((CodeReviewState.Open, "Fix the login"), (published.Item.State, published.Item.Title));
        Assert.Equal((CodeReviewState.Draft, "WIP: Fix the login"), (drafted.Item.State, drafted.Item.Title));
        Assert.Equal("WIP: Fix the login", blank.Item.Title);
        Assert.Equal(longTitle[..1024], limited.Item.Title);
    }

    [Fact]
    public async Task Query_AppliesTheFiltersBeforeTheLimit_AndCountsEveryMatchingPullRequest()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"),
            Item(2, CodeReviewState.Open, now.AddHours(-2), "b1", author: "bob", title: "Add 100% coverage"),
            Item(3, CodeReviewState.Open, now.AddHours(-3), "c1"),
            Item(4, CodeReviewState.Merged, now.AddHours(-4), "d1", author: "bob"),
            Item(5, CodeReviewState.Open, now.AddHours(-5), "e1", author: "carol"),
        ]);
        this._provider.Details[2] = new PullRequestIndexDetails(
            PullRequestBuildStatus.None,
            [new PullRequestIndexReviewer(new PullRequestIndexPerson("dave", "Dave"), PullRequestVote.ChangesRequested, false)]);
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        await refresher.RefreshSourceAsync(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id, default);
        var store = this.Store();

        var oldest = await store.QueryAsync(Filter([clientId], limit: 1) with { Authors = ["CAROL"] }, default);
        Assert.Equal(5, Number(Assert.Single(oldest.PullRequests)));
        Assert.Equal(1, oldest.Total);

        var limited = await store.QueryAsync(Filter([clientId], limit: 2), default);
        Assert.Equal(new[] { 1, 2 }, limited.PullRequests.Select(Number));
        Assert.Equal(5, limited.Total);

        var next = await store.QueryAsync(Filter([clientId], limit: 2) with { Offset = 2 }, default);
        Assert.Equal(new[] { 3, 4 }, next.PullRequests.Select(Number));
        Assert.Equal(5, next.Total);

        var open = await store.QueryAsync(Filter([clientId]) with { States = [CodeReviewState.Open], Authors = ["bob"] }, default);
        Assert.Equal(new[] { 2 }, open.PullRequests.Select(Number));
        Assert.Equal(
            new[] { 2 }, (await store.QueryAsync(Filter([clientId]) with { Votes = [PullRequestVoteSummary.ChangesRequested] }, default))
            .PullRequests.Select(Number));
        Assert.Equal(new[] { 2 }, (await store.QueryAsync(Filter([clientId]) with { Search = "100%" }, default)).PullRequests.Select(Number));
        Assert.Equal(0, (await store.QueryAsync(Filter([clientId]) with { Search = "1_0" }, default)).Total);
        Assert.Equal(new[] { 3 }, (await store.QueryAsync(Filter([clientId]) with { Search = "#3" }, default)).PullRequests.Select(Number));
        Assert.Equal(5, (await store.QueryAsync(Filter([clientId]) with { Owner = "ACME", Repositories = ["acme/other", "Acme/Shop"] }, default)).Total);
        Assert.Equal(0, (await store.QueryAsync(Filter([clientId]) with { Repositories = ["acme/other"] }, default)).Total);
        var ofBob = await store.QueryAsync(Filter([clientId]) with { Authors = ["bob"] }, default);
        var ofCarol = await store.QueryAsync(Filter([clientId]) with { Authors = ["carol"] }, default);
        var ofBoth = await store.QueryAsync(Filter([clientId]) with { Authors = ["bob", "CAROL"] }, default);
        Assert.True(ofBob.Total > 0 && ofCarol.Total > 0);
        Assert.Equal(ofBob.Total + ofCarol.Total, ofBoth.Total);
        Assert.Equal(0, (await store.QueryAsync(Filter([clientId]) with { Owner = "other" }, default)).Total);

        var facets = await store.GetFacetsAsync([clientId], [CodeReviewState.Merged], null, default);
        Assert.Equal(new[] { "bob" }, facets.Authors.Select(author => author.Login));
        Assert.Equal(new[] { "acme" }, facets.Owners);
    }

    // The chat reads only the sources of its scope. Null leaves the list without this filter, and an empty collection lists
    // nothing.
    [Fact]
    public async Task Query_ReadsOnlyTheGivenSources()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"));
        await this.RefreshAsync(clientId, connectionId);
        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        var store = this.Store();

        var listed = await store.QueryAsync(Filter([clientId]) with { SourceIds = [source, Guid.NewGuid()] }, default);
        var other = await store.QueryAsync(Filter([clientId]) with { SourceIds = [Guid.NewGuid()] }, default);
        var none = await store.QueryAsync(Filter([clientId]) with { SourceIds = [] }, default);

        Assert.Equal((1, 1), (listed.Total, listed.PullRequests.Count));
        Assert.Equal((0, 0), (other.Total, other.PullRequests.Count));
        Assert.Equal((0, 0), (none.Total, none.PullRequests.Count));
    }

    [Fact]
    public async Task Query_DecidesTheStateByTheCopyWithTheNewestChange_AndListsNoPullRequestOfAnotherClient()
    {
        var (alpha, alphaConnection) = await this.SeedClientAsync("Alpha");
        var (beta, betaConnection) = await this.SeedClientAsync("Beta");
        var (gamma, gammaConnection) = await this.SeedClientAsync("Gamma");
        var now = this._clock.GetUtcNow();
        this._provider.Items.Add(Item(7, CodeReviewState.Open, now.AddHours(-1), "a1"));
        await this.RefreshAsync(alpha, alphaConnection);

        // The pull request is merged, and only Beta refreshes before the list is read.
        this._provider.Items[0] = Item(7, CodeReviewState.Merged, now.AddMinutes(-1), "a1");
        await this.RefreshAsync(beta, betaConnection);
        this._provider.Items.Add(Item(9, CodeReviewState.Open, now, "z1", author: "mallory"));
        await this.RefreshAsync(gamma, gammaConnection);
        var store = this.Store();

        var open = await store.QueryAsync(Filter([alpha, beta]) with { States = [CodeReviewState.Open] }, default);
        Assert.Empty(open.PullRequests);
        Assert.Equal(0, open.Total);

        var merged = await store.QueryAsync(Filter([alpha, beta]) with { States = [CodeReviewState.Merged] }, default);
        var copies = Assert.Single(merged.PullRequests);
        Assert.Equal(1, merged.Total);
        Assert.Equal(CodeReviewState.Merged, copies[0].Entry.Item.State);
        Assert.Equal(new[] { alpha, beta }.Order(), copies.Select(copy => copy.Source.ClientId).Order());

        var all = await store.QueryAsync(Filter([alpha, beta]), default);
        Assert.Equal(new[] { 7 }, all.PullRequests.Select(Number));
        var facets = await store.GetFacetsAsync([alpha, beta], null, null, default);
        Assert.DoesNotContain(facets.Authors, author => author.Login == "mallory");

        // The open copy of Alpha is older than the merged copy of Beta, so it offers no filter choice for open pull
        // requests.
        var openFacets = await store.GetFacetsAsync([alpha, beta], [CodeReviewState.Open], null, default);
        Assert.Empty(openFacets.Owners);
        Assert.Empty(openFacets.Repositories);
        Assert.Empty(openFacets.Authors);
        var mergedFacets = await store.GetFacetsAsync([alpha, beta], [CodeReviewState.Merged], null, default);
        Assert.Equal(new[] { "acme" }, mergedFacets.Owners);
        Assert.Equal("alice", Assert.Single(mergedFacets.Authors).Login);
        Assert.Contains(9, (await store.QueryAsync(Filter([gamma]), default)).PullRequests.Select(Number));
        Assert.Empty((await store.QueryAsync(Filter([]), default)).PullRequests);
    }

    [Fact]
    public async Task Classification_StoresTheAreaPathsAndTeams_AndTheListFiltersByThemAcrossTheCopies()
    {
        var (alpha, alphaConnection) = await this.SeedClientAsync("Alpha");
        var (beta, betaConnection) = await this.SeedClientAsync("Beta");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange([Item(7, CodeReviewState.Open, now.AddHours(-1), "a1"), Item(8, CodeReviewState.Open, now.AddHours(-2), "b1")]);
        this._classifier.Links[7] = [101, 102];
        this._classifier.Links[8] = [103];
        this._classifier.Areas[101] = new PullRequestWorkItemArea(101, @"Platform\Payments", "Shop");
        this._classifier.Areas[102] = new PullRequestWorkItemArea(102, @"platform\payments", "Shop");
        this._classifier.Areas[103] = new PullRequestWorkItemArea(103, @"Platform\Payments-Legacy", "Shop");
        var payments = new PullRequestIndexTeam("team-payments", "Payments", "Shop");
        var platform = new PullRequestIndexTeam("team-platform", "Platform", "Shop");
        this._classifier.TeamAreas["Shop"] = [new(payments, @"Platform\Payments", false), new(platform, "Platform", true)];
        await this.RefreshAsync(alpha, alphaConnection, classify: true);

        // Beta reads the same pull requests later and without the work items, so its copies come first and carry no area
        // paths.
        this._clock.Advance(TimeSpan.FromMinutes(1));
        await this.RefreshAsync(beta, betaConnection);
        var store = this.Store();

        Assert.Equal(1, this._classifier.TeamReads);
        var seven = (await this.RowsAsync(alpha)).Single(row => row.Entry.Item.Number == 7).Entry.Classification;
        Assert.NotNull(seven);
        Assert.Equal(new[] { @"Platform\Payments" }, seven.AreaPaths);
        Assert.Equal(new[] { payments, platform }, seven.Teams);
        Assert.Equal("a1", seven.HeadSha);

        var both = Filter([alpha, beta]);
        Assert.Equal(new[] { 7, 8 }, (await store.QueryAsync(both with { AreaPath = "PLATFORM" }, default)).PullRequests.Select(Number));
        Assert.Equal(new[] { 7 }, (await store.QueryAsync(both with { AreaPath = @"Platform\Payments" }, default)).PullRequests.Select(Number));
        Assert.Equal(0, (await store.QueryAsync(both with { AreaPath = @"Platform\Pay" }, default)).Total);
        Assert.Equal(new[] { 7 }, (await store.QueryAsync(both with { Team = "team-payments" }, default)).PullRequests.Select(Number));
        Assert.Equal(new[] { 7, 8 }, (await store.QueryAsync(both with { Team = "team-platform" }, default)).PullRequests.Select(Number));
        Assert.Equal(0, (await store.QueryAsync(Filter([beta]) with { AreaPath = "Platform" }, default)).Total);

        var facets = await store.GetFacetsAsync([alpha, beta], null, null, default);
        Assert.Equal(new[] { "Platform", @"Platform\Payments", @"Platform\Payments-Legacy" }, facets.AreaPaths);
        Assert.Equal(new[] { payments, platform }, facets.Teams);
        Assert.Empty((await store.GetFacetsAsync([beta], null, null, default)).AreaPaths!);
    }

    [Fact]
    public async Task Classification_GivesEachTeamReadItsOwnTimeout_SoAProjectWithManyTeamsIsRead()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        this._provider.Items.Add(Item(7, CodeReviewState.Open, this._clock.GetUtcNow().AddHours(-1), "a1"));
        this._classifier.Links[7] = [101];
        this._classifier.Areas[101] = new PullRequestWorkItemArea(101, @"Platform\Payments", "Shop");
        var teams = Enumerable.Range(1, 4).Select(index => new PullRequestIndexTeam($"team-{index}", $"Team {index}", "Shop")).ToList();
        this._classifier.TeamAreas["Shop"] = teams.Select(team => new PullRequestTeamArea(team, "Platform", true)).ToArray();

        // Each read takes 40 seconds; the four reads take longer than one provider timeout of a minute together.
        this._classifier.OnTeamFieldRead = () => this._clock.Advance(TimeSpan.FromSeconds(40));
        await this.RefreshAsync(clientId, connectionId, classify: true);

        Assert.Equal(teams.Select(team => team.Id), this._classifier.TeamFieldReads);
        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.Null(source.DetailsFailure);
        Assert.Equal(teams, (await this.RowsAsync(clientId)).Single().Entry.Classification!.Teams);
    }

    [Fact]
    public async Task Classification_KeepsTheTeamsOfProjectsOfTheSameNameInTwoOrganizationsApart()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var acme = $"{this._host}/acme";
        var umbrella = $"{this._host}/umbrella";
        var enumerator = Substitute.For<IPullRequestIndexRepositoryEnumerator>();
        enumerator.ListAsync(clientId, Arg.Any<CancellationToken>()).Returns(
            new PullRequestIndexEnumeration(
            [
                new PullRequestIndexRepository(
                    connectionId, ScmProvider.Forgejo, this._host, acme, "Shop", "201", "Shop", "Shop/shop", "shop", "Shop", "acme/Shop/shop"),
                new PullRequestIndexRepository(
                    connectionId, ScmProvider.Forgejo, this._host, umbrella, "Shop", "202", "Shop", "Shop/shop", "shop", "Shop", "umbrella/Shop/shop"),
            ], null));
        this._provider.Items.Add(Item(7, CodeReviewState.Open, this._clock.GetUtcNow().AddHours(-1), "a1"));
        this._classifier.Links[7] = [101];
        this._classifier.Areas[101] = new PullRequestWorkItemArea(101, @"Platform\Payments", "Shop");
        var acmeTeam = new PullRequestIndexTeam("team-acme", "Payments", "Shop");
        var umbrellaTeam = new PullRequestIndexTeam("team-umbrella", "Payments", "Shop");
        this._classifier.ScopedTeamAreas[$"{acme}|Shop"] = [new(acmeTeam, "Platform", true)];
        this._classifier.ScopedTeamAreas[$"{umbrella}|Shop"] = [new(umbrellaTeam, "Platform", true)];

        var refresher = this.Refresher(enumerator, classify: true);
        await refresher.RefreshClientAsync(clientId, default);
        var sources = await this.Store().ListSourcesAsync([clientId], default);
        foreach (var source in sources)
        {
            await refresher.RefreshSourceAsync(source.Id, default);
        }

        Assert.Equal(new[] { acme, umbrella }, this._classifier.TeamReadScopes.Order());
        var scopeOf = sources.ToDictionary(source => source.Id, source => source.ProviderScopePath);
        var teamsByScope = (await this.RowsAsync(clientId)).ToDictionary(row => scopeOf[row.Entry.SourceId], row => row.Entry.Classification!.Teams);
        Assert.Equal(new[] { acmeTeam }, teamsByScope[acme]);
        Assert.Equal(new[] { umbrellaTeam }, teamsByScope[umbrella]);
    }

    [Fact]
    public async Task Classification_DerivesNoTeam_WhenTheTeamFieldOfTheProjectIsNotTheAreaPath()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        this._provider.Items.Add(Item(7, CodeReviewState.Open, this._clock.GetUtcNow().AddHours(-1), "a1"));
        this._classifier.Links[7] = [101];
        this._classifier.Areas[101] = new PullRequestWorkItemArea(101, @"Platform\Payments", "Shop");
        var first = new PullRequestIndexTeam("team-1", "Squad 1", "Shop");
        var second = new PullRequestIndexTeam("team-2", "Squad 2", "Shop");
        this._classifier.TeamAreas["Shop"] = [new(first, @"Platform\Payments", false), new(second, "Platform", true)];
        this._classifier.OtherTeamFieldProjects.Add("Shop");

        await this.RefreshAsync(clientId, connectionId, classify: true);

        // The first team tells the team field of the project, so ProPR reads no further team.
        Assert.Equal(new[] { "team-1" }, this._classifier.TeamFieldReads);
        var classification = (await this.RowsAsync(clientId)).Single().Entry.Classification!;
        Assert.Equal(new[] { @"Platform\Payments" }, classification.AreaPaths);
        Assert.Empty(classification.Teams);
        Assert.Null(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).DetailsFailure);
    }

    [Fact]
    public async Task Classification_ReadsAnOpenPullRequestAgainAfterTheIntervalOrAChange_AndAMergedOneOnce()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        this._provider.Items.AddRange([Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"), Item(2, CodeReviewState.Merged, now.AddHours(-2), "b1")]);
        this._classifier.Links[1] = [201];
        this._classifier.Links[2] = [202];
        this._classifier.Areas[201] = new PullRequestWorkItemArea(201, @"Shop\Web", "Shop");
        this._classifier.Areas[202] = new PullRequestWorkItemArea(202, @"Shop\Api", "Shop");
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"), classify: true);
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(new[] { 1, 2 }, this._classifier.LinkReads);

        this._classifier.LinkReads.Clear();
        this._clock.Advance(TimeSpan.FromMinutes(3));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Empty(this._classifier.LinkReads);

        this._clock.Advance(TimeSpan.FromMinutes(8));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(new[] { 1 }, this._classifier.LinkReads);

        this._classifier.LinkReads.Clear();
        this._clock.Advance(TimeSpan.FromMinutes(3));
        this._provider.Items[0] = Item(1, CodeReviewState.Open, this._clock.GetUtcNow().AddMinutes(-1), "a2");
        this._classifier.Areas[201] = new PullRequestWorkItemArea(201, @"Shop\Mobile", "Shop");
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(new[] { 1 }, this._classifier.LinkReads);
        var rows = await this.RowsAsync(clientId);
        Assert.Equal(new[] { @"Shop\Mobile" }, rows.Single(row => row.Entry.Item.Number == 1).Entry.Classification!.AreaPaths);
        Assert.Equal(new[] { @"Shop\Api" }, rows.Single(row => row.Entry.Item.Number == 2).Entry.Classification!.AreaPaths);
    }

    [Fact]
    public async Task Classification_ReadsStoredMergedPullRequests_AndAFailedReadKeepsTheStoredValuesAndWaitsForTheInterval()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();

        // The provider lists two pull requests per page, newest change first, so a later refresh reads the first page
        // and stops before the merged pull request.
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, now.AddHours(-1), "a1"),
            Item(3, CodeReviewState.Open, now.AddMinutes(-90), "c1"),
            Item(2, CodeReviewState.Merged, now.AddHours(-2), "b1"),
        ]);
        this._classifier.Links[1] = [201];
        this._classifier.Links[2] = [202];
        this._classifier.Areas[201] = new PullRequestWorkItemArea(201, @"Shop\Web", "Shop");
        this._classifier.Areas[202] = new PullRequestWorkItemArea(202, @"Shop\Api", "Shop");
        var withoutWorkItems = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await withoutWorkItems.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        await withoutWorkItems.RefreshSourceAsync(sourceId, default);
        Assert.All(await this.RowsAsync(clientId), row => Assert.Null(row.Entry.Classification));

        // The merged pull request changed before the watermark, so the refresh does not read it, and the classification
        // reads it from the index.
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"), classify: true);
        this._clock.Advance(TimeSpan.FromMinutes(3));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(new[] { 1, 2, 3 }, this._classifier.LinkReads.Order());
        Assert.Equal(new[] { @"Shop\Api" }, (await this.RowsAsync(clientId)).Single(row => row.Entry.Item.Number == 2).Entry.Classification!.AreaPaths);

        this._classifier.LinkReads.Clear();
        this._classifier.FailingLinks.Add(1);
        this._clock.Advance(TimeSpan.FromMinutes(3));
        this._provider.Items[0] = Item(1, CodeReviewState.Open, this._clock.GetUtcNow().AddMinutes(-1), "a2");
        await refresher.RefreshSourceAsync(sourceId, default);
        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.Equal("Area paths and teams of 1 pull request could not be read: The work items of 1 could not be read.", source.DetailsFailure);
        Assert.Null(source.LastFailure);
        var kept = (await this.RowsAsync(clientId)).Single(row => row.Entry.Item.Number == 1).Entry;
        Assert.Equal(new[] { @"Shop\Web" }, kept.Classification!.AreaPaths);
        Assert.Equal("a1", kept.Classification.HeadSha);

        this._classifier.LinkReads.Clear();
        this._classifier.FailingLinks.Clear();
        this._clock.Advance(TimeSpan.FromMinutes(3));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Empty(this._classifier.LinkReads);

        // The changed pull request comes first; the ten minutes of the other open pull request have passed as well.
        this._clock.Advance(TimeSpan.FromMinutes(8));
        await refresher.RefreshSourceAsync(sourceId, default);
        Assert.Equal(new[] { 1, 3 }, this._classifier.LinkReads);
        Assert.Null(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).DetailsFailure);
        Assert.Equal("a2", (await this.RowsAsync(clientId)).Single(row => row.Entry.Item.Number == 1).Entry.Classification!.HeadSha);
    }

    [Fact]
    public async Task Completion_OfARefreshWhoseLeaseAnotherRefreshTookOver_StoresNothing()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        await this.Refresher(this.Enumerator(clientId, connectionId, "shop")).RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        var now = this._clock.GetUtcNow();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var entry = new PullRequestIndexEntry(sourceId, Item(1, CodeReviewState.Open, now, "a1"), PullRequestBuildStatus.None, [], null, null);
        var store = this.Store();

        Assert.NotNull(await store.TryLeaseSourceAsync(sourceId, first, now, now.AddMinutes(3), default));
        Assert.NotNull(await store.TryLeaseSourceAsync(sourceId, second, now.AddMinutes(3), now.AddMinutes(6), default));
        var late = await store.CompleteSourceAsync(
            sourceId, first, [entry], now, null, null, now, now.AddMinutes(4), now.AddMinutes(6), now.AddDays(-30), default);

        Assert.Equal(PullRequestIndexCompletion.LeaseLost, late);
        Assert.Empty(await store.GetEntriesAsync(sourceId, [1], default));
        Assert.Null(await store.TryLeaseSourceAsync(sourceId, Guid.NewGuid(), now.AddMinutes(4), now.AddMinutes(7), default));
        var source = Assert.Single(await store.ListSourcesAsync([clientId], default));
        Assert.Equal(now.AddMinutes(6), source.LeaseUntil);
    }

    [Fact]
    public async Task AForcedRefreshWhileARefreshRuns_KeepsTheSourceDue_AndAsksForAnotherRun()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        this._provider.Items.Add(Item(1, CodeReviewState.Open, this._clock.GetUtcNow().AddHours(-1), "a1"));
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        // The first refresh of a source lists twice, the open pull requests and the changes; the user forces once.
        var forced = false;
        this._provider.DuringList = async () =>
        {
            if (forced)
            {
                return;
            }

            forced = true;
            this._clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await this.Store().TryForceAsync(clientId, this._clock.GetUtcNow(), this._options.ForcedRefreshInterval, default));
        };

        Assert.True(await refresher.RefreshSourceAsync(sourceId, default));

        this._provider.DuringList = null;
        Assert.True(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).NextRefreshAt <= this._clock.GetUtcNow());
        Assert.False(await refresher.RefreshSourceAsync(sourceId, default));
        Assert.True(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).NextRefreshAt > this._clock.GetUtcNow());
    }

    [Fact]
    public async Task AProviderThatDoesNotAnswerInTime_FailsTheRefresh_AndReleasesTheLease()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"));
        await refresher.RefreshClientAsync(clientId, default);
        var sourceId = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id;
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this._provider.DuringList = async () =>
        {
            listing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, this._provider.CallToken);
        };

        var refresh = refresher.RefreshSourceAsync(sourceId, default);
        await listing.Task.WaitAsync(TimeSpan.FromSeconds(30));
        this._clock.Advance(this._options.ProviderCallTimeout);
        await refresh.WaitAsync(TimeSpan.FromSeconds(30));

        var source = Assert.Single(await this.Store().ListSourcesAsync([clientId], default));
        Assert.Equal("The provider did not answer in time.", source.LastFailure);
        Assert.Null(source.LeaseUntil);
        Assert.Null(source.Watermark);
    }

    [Fact]
    public async Task ReviewLookup_ReturnsTheLatestJobPerProviderHostRepositoryAndNumber_OfTheGivenClients()
    {
        var (clientId, _) = await this.SeedClientAsync("Client");
        var (otherClientId, _) = await this.SeedClientAsync("Other");
        var otherHost = $"https://git-{Guid.NewGuid():N}.example.com";
        var now = this._clock.GetUtcNow();
        var older = Job(clientId, ScmProvider.Forgejo, this._host, now.AddHours(-2));
        var latest = Job(clientId, ScmProvider.Forgejo, this._host, now.AddHours(-1));
        var onOtherHost = Job(clientId, ScmProvider.Forgejo, otherHost, now.AddHours(-3));
        var onGitHub = Job(clientId, ScmProvider.GitHub, this._host, now.AddHours(-4));
        var ofOtherClient = Job(otherClientId, ScmProvider.Forgejo, this._host, now);
        await using (var db = this.NewContext())
        {
            db.ReviewJobs.AddRange(older, latest, onOtherHost, onGitHub, ofOtherClient);
            await db.SaveChangesAsync();
        }

        var reviews = await new PullRequestReviewLookup(new ContextFactory(this._dbOptions)).GetLatestAsync([clientId], ["101"], default);

        Assert.Equal(
            new[] { latest.Id, onOtherHost.Id, onGitHub.Id }.Order(),
            reviews.Select(review => review.JobId).Order());
        var forgejo = reviews.Single(review => review.JobId == latest.Id);
        Assert.Equal(ScmProvider.Forgejo, forgejo.Provider);
        Assert.Equal(this._host, forgejo.HostBaseUrl);
        Assert.Equal(5, forgejo.PullRequestNumber);
    }

    // Every unfinished job of the given clients and repositories comes back, also when a newer job of the same pull
    // request has finished. Finished jobs, jobs of another repository and jobs of another client stay out.
    [Fact]
    public async Task ReviewLookup_ReturnsEveryUnfinishedJobOfTheGivenClientsAndRepositories()
    {
        var (clientId, _) = await this.SeedClientAsync("Client");
        var (otherClientId, _) = await this.SeedClientAsync("Other");
        var now = this._clock.GetUtcNow();
        var running = Job(clientId, ScmProvider.Forgejo, this._host, now.AddHours(-2));
        running.Status = JobStatus.Processing;
        var held = Job(clientId, ScmProvider.Forgejo, this._host, now.AddHours(-3));
        held.Status = JobStatus.BudgetHeld;
        var finished = Job(clientId, ScmProvider.Forgejo, this._host, now.AddHours(-1));
        finished.Status = JobStatus.Completed;
        var ofOtherRepository = new ReviewJob(
            new CodeReviewSourceContext(ScmProvider.Forgejo, this._host, "acme", "acme/other", CodeReviewPlatformKind.PullRequest, "5"),
            Guid.NewGuid(), clientId, this._host, "acme", "102", 5, 1) { SubmittedAt = now };
        var ofOtherClient = Job(otherClientId, ScmProvider.Forgejo, this._host, now);
        await using (var db = this.NewContext())
        {
            db.ReviewJobs.AddRange(running, held, finished, ofOtherRepository, ofOtherClient);
            await db.SaveChangesAsync();
        }

        var active = await new PullRequestReviewLookup(new ContextFactory(this._dbOptions)).GetActiveAsync([clientId], ["101"], default);

        Assert.Equal(new[] { running.Id, held.Id }.Order(), active.Select(review => review.JobId).Order());
        Assert.Equal(JobStatus.Processing, active.Single(review => review.JobId == running.Id).Status);
        Assert.All(active, review => Assert.Equal((this._host, 5), (review.HostBaseUrl, review.PullRequestNumber)));
    }

    // The pull request list compares the repository identifier as the stop of the reviews does, without case and
    // surrounding spaces, so it reads a job that wrote the identifier in another spelling. The scope coordinate comes with
    // the job, because it locates a job that recorded no host.
    [Fact]
    public async Task ReviewLookup_ReadsTheUnfinishedJobsOfARepositoryInAnotherSpelling()
    {
        var (clientId, _) = await this.SeedClientAsync("Client");
        var spelled = new ReviewJob(
            new CodeReviewSourceContext(ScmProvider.Forgejo, this._host, "acme", "Acme/Shop", CodeReviewPlatformKind.PullRequest, "5"),
            Guid.NewGuid(), clientId, this._host + "/acme", "acme", " Acme/Shop", 5, 1) { SubmittedAt = this._clock.GetUtcNow(), Status = JobStatus.Pending };
        await using (var db = this.NewContext())
        {
            db.ReviewJobs.Add(spelled);
            await db.SaveChangesAsync();
        }

        var active = await new PullRequestReviewLookup(new ContextFactory(this._dbOptions)).GetActiveAsync([clientId], ["acme/shop"], default);

        var review = Assert.Single(active);
        Assert.Equal(spelled.Id, review.JobId);
        Assert.Equal(this._host + "/acme", review.ProviderScopePath);
    }

    // The query trims the stored repository identifier with the trim function of PostgreSQL, and PullRequestReviewMatch
    // trims the identifiers that it compares. Both remove spaces and keep a tab, so the query and the rule decide alike
    // which jobs belong to the repository.
    [Fact]
    public async Task ReviewLookup_TrimsTheSameCharactersAsTheMatchingRule()
    {
        var (clientId, _) = await this.SeedClientAsync("Client");

        ReviewJob Spelled(string repositoryId) => new(
            new CodeReviewSourceContext(ScmProvider.Forgejo, this._host, "acme", "acme/shop", CodeReviewPlatformKind.PullRequest, "5"),
            Guid.NewGuid(), clientId, this._host, "acme", repositoryId, 5, 1) { SubmittedAt = this._clock.GetUtcNow(), Status = JobStatus.Pending };

        var spaced = Spelled(" Acme/Shop ");
        var tabbed = Spelled("Acme/Shop\t");
        await using (var db = this.NewContext())
        {
            db.ReviewJobs.AddRange(spaced, tabbed);
            await db.SaveChangesAsync();
        }

        var lookup = new PullRequestReviewLookup(new ContextFactory(this._dbOptions));
        var active = await lookup.GetActiveAsync([clientId], ["acme/shop"], default);
        var ofPullRequest = await lookup.GetJobsAsync(clientId, "acme/shop", 5, PullRequestReviewActivity.ActiveStatuses, default);

        Assert.Equal([spaced.Id], active.Select(review => review.JobId));
        Assert.Equal([spaced.Id], ofPullRequest.Select(review => review.JobId));
        Assert.Equal(
            new[] { true, false },
            new[] { spaced, tabbed }.Select(job =>
                PullRequestReviewMatch.RepositoryKey(job.RepositoryId) == PullRequestReviewMatch.RepositoryKey("acme/shop")));
    }

    // The prune works on every source of the database, also on the sources of the tests before, so these tests check the
    // rows of their own client and not the number of removed pull requests.
    [Fact]
    public async Task Prune_RemovesPullRequestsInEveryStateChangedBeforeTheHistory_WithoutARefresh()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var start = this._clock.GetUtcNow();
        this._provider.Items.AddRange(
        [
            Item(1, CodeReviewState.Open, start.AddDays(-10), "a1"),
            Item(2, CodeReviewState.Merged, start.AddDays(-10), "b1"),
            Item(3, CodeReviewState.Closed, start.AddDays(-20), "c1"),
            Item(4, CodeReviewState.Open, start.AddDays(-20), "d1"),
        ]);
        await this.RefreshAsync(clientId, connectionId);
        var watermark = Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Watermark;

        this._clock.Advance(TimeSpan.FromDays(15));
        var now = this._clock.GetUtcNow();
        Assert.True(await this.Store().PruneAsync(now - this._options.History, now, default) >= 1);

        Assert.Equal(new[] { 1, 2 }, (await this.RowsAsync(clientId)).Select(row => row.Entry.Item.Number).Order());
        Assert.Equal(watermark, Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Watermark);
    }

    [Fact]
    public async Task Prune_RemovesEveryPullRequestOfARepositoryWithoutASuccessfulRefreshForTheHistory_AndTheNextRefreshReadsItAgain()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var start = this._clock.GetUtcNow();
        this._provider.Items.AddRange([Item(1, CodeReviewState.Open, start, "a1"), Item(2, CodeReviewState.Draft, start, "b1")]);
        await this.RefreshAsync(clientId, connectionId);
        var store = this.Store();

        this._clock.Advance(this._options.History - TimeSpan.FromMinutes(1));
        var now = this._clock.GetUtcNow();
        await store.PruneAsync(now - this._options.History, now, default);
        Assert.Equal(2, (await this.RowsAsync(clientId)).Count);

        this._clock.Advance(TimeSpan.FromMinutes(2));
        now = this._clock.GetUtcNow();
        await store.PruneAsync(now - this._options.History, now, default);

        Assert.Empty(await this.RowsAsync(clientId));
        var source = Assert.Single(await store.ListSourcesAsync([clientId], default));
        Assert.Null(source.Watermark);

        // The source has no watermark after the prune, so the next refresh reads the repository like a first refresh and
        // finds the open pull requests that changed within the history window.
        this._provider.Items.Clear();
        this._provider.Items.AddRange([Item(1, CodeReviewState.Open, now.AddDays(-5), "a1"), Item(2, CodeReviewState.Draft, now.AddDays(-1), "b1")]);
        this._provider.Queries.Clear();
        await this.Refresher(this.Enumerator(clientId, connectionId, "shop")).RefreshSourceAsync(source.Id, default);

        Assert.Equal(new[] { 1, 2 }, (await this.RowsAsync(clientId)).Select(row => row.Entry.Item.Number).Order());
        Assert.Contains(this._provider.Queries, query => query.OpenOnly);
    }

    [Fact]
    public async Task Prune_SkipsARepositoryWhileItsLeaseRuns_AndTakesTheExpiredLeaseOfAStaleRepository()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        this._provider.Items.Add(Item(1, CodeReviewState.Open, this._clock.GetUtcNow().AddDays(-1), "a1"));
        await this.RefreshAsync(clientId, connectionId);
        var store = this.Store();
        var sourceId = Assert.Single(await store.ListSourcesAsync([clientId], default)).Id;

        this._clock.Advance(this._options.History + TimeSpan.FromDays(1));
        var leasedAt = this._clock.GetUtcNow();
        var owner = Guid.NewGuid();
        Assert.NotNull(await store.TryLeaseSourceAsync(sourceId, owner, leasedAt, leasedAt.AddMinutes(3), default));
        await store.PruneAsync(leasedAt - this._options.History, leasedAt, default);
        Assert.Single(await this.RowsAsync(clientId));

        this._clock.Advance(TimeSpan.FromMinutes(4));
        var now = this._clock.GetUtcNow();
        await store.PruneAsync(now - this._options.History, now, default);

        Assert.Empty(await this.RowsAsync(clientId));
        Assert.Null(Assert.Single(await store.ListSourcesAsync([clientId], default)).LeaseUntil);
        var entry = new PullRequestIndexEntry(sourceId, Item(2, CodeReviewState.Open, now, "b1"), PullRequestBuildStatus.None, [], null, null);
        var late = await store.CompleteSourceAsync(
            sourceId, owner, [entry], leasedAt, null, null, leasedAt, now, now.AddMinutes(2), now - this._options.History, default);
        Assert.Equal(PullRequestIndexCompletion.LeaseLost, late);
        Assert.Empty(await this.RowsAsync(clientId));
    }

    [Fact]
    public async Task Prune_RemovesClosedPullRequestsOfARecentlyRefreshedRepositoryWithAnExpiredLease_AndReleasesTheLease()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var start = this._clock.GetUtcNow();
        this._provider.Items.AddRange([Item(1, CodeReviewState.Open, start.AddDays(-1), "a1"), Item(2, CodeReviewState.Closed, start.AddDays(-29), "b1")]);
        await this.RefreshAsync(clientId, connectionId);
        var store = this.Store();
        var sourceId = Assert.Single(await store.ListSourcesAsync([clientId], default)).Id;

        // A refresh that stopped without completing leaves its lease behind.
        this._clock.Advance(TimeSpan.FromDays(2));
        var leasedAt = this._clock.GetUtcNow();
        var owner = Guid.NewGuid();
        Assert.NotNull(await store.TryLeaseSourceAsync(sourceId, owner, leasedAt, leasedAt.AddMinutes(3), default));
        this._clock.Advance(TimeSpan.FromMinutes(4));
        var now = this._clock.GetUtcNow();
        await store.PruneAsync(now - this._options.History, now, default);

        Assert.Equal(new[] { 1 }, (await this.RowsAsync(clientId)).Select(row => row.Entry.Item.Number));
        var source = Assert.Single(await store.ListSourcesAsync([clientId], default));
        Assert.Null(source.LeaseUntil);
        Assert.NotNull(source.Watermark);
        var closedAgain = new PullRequestIndexEntry(
            sourceId, Item(2, CodeReviewState.Closed, start.AddDays(-29), "b1"), PullRequestBuildStatus.None, [], null, null);
        Assert.Equal(
            PullRequestIndexCompletion.LeaseLost,
            await store.CompleteSourceAsync(
                sourceId, owner, [closedAgain], source.Watermark, null, null, leasedAt, now, now.AddMinutes(2), now - this._options.History, default));
        Assert.Equal(new[] { 1 }, (await this.RowsAsync(clientId)).Select(row => row.Entry.Item.Number));
    }

    [Fact]
    public async Task Prune_TakesEverySourceOfABacklogLargerThanOneBatch()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        const int Sources = 250;
        for (var index = 0; index < Sources; index++)
        {
            await this.AddSourceWithAClosedPullRequestAsync(clientId, connectionId, $"repo{index}", now);
        }

        Assert.True(await this.Store().PruneAsync(now - this._options.History, now, default) >= Sources);

        await using var check = this.NewContext();
        Assert.False(await check.PullRequestIndexEntries.AnyAsync(entry => entry.Source!.ClientId == clientId));
        Assert.Equal(Sources, await check.PullRequestIndexSources.CountAsync(source => source.ClientId == clientId && source.Watermark != null));
    }

    [Fact]
    public async Task Prune_SkipsARepositoryThatAnotherTransactionLocks_AndTakesItInTheNextRun()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        var now = this._clock.GetUtcNow();
        var lockedId = await this.AddSourceWithAClosedPullRequestAsync(clientId, connectionId, "locked", now);
        var freeId = await this.AddSourceWithAClosedPullRequestAsync(clientId, connectionId, "free", now);
        var store = this.Store();

        await using (var holder = this.NewContext())
        {
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM pull_request_index_sources WHERE id = {lockedId} FOR UPDATE");

            await store.PruneAsync(now - this._options.History, now, default).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(new[] { lockedId }, await this.SourcesWithEntriesAsync(lockedId, freeId));
            await transaction.RollbackAsync();
        }

        await store.PruneAsync(now - this._options.History, now, default);
        Assert.Empty(await this.SourcesWithEntriesAsync(lockedId, freeId));
    }

    [Fact]
    public async Task Prune_CountsARepositoryWithoutASuccessfulRefreshFromItsCreation()
    {
        var (clientId, connectionId) = await this.SeedClientAsync("Client");
        await this.Refresher(this.Enumerator(clientId, connectionId, "shop")).RefreshClientAsync(clientId, default);
        var store = this.Store();
        var sourceId = Assert.Single(await store.ListSourcesAsync([clientId], default)).Id;

        // A refresh that failed after the first page stores what it read and leaves the repository without a success.
        this._clock.Advance(TimeSpan.FromDays(1));
        var leasedAt = this._clock.GetUtcNow();
        var owner = Guid.NewGuid();
        Assert.NotNull(await store.TryLeaseSourceAsync(sourceId, owner, leasedAt, leasedAt.AddMinutes(3), default));
        var entry = new PullRequestIndexEntry(sourceId, Item(1, CodeReviewState.Open, leasedAt, "a1"), PullRequestBuildStatus.None, [], null, null);
        Assert.Equal(
            PullRequestIndexCompletion.Stored,
            await store.CompleteSourceAsync(
                sourceId, owner, [entry], null, "The provider did not answer in time.", null, leasedAt, leasedAt, leasedAt.AddMinutes(2),
                leasedAt - this._options.History, default));
        Assert.Null(Assert.Single(await store.ListSourcesAsync([clientId], default)).RefreshedAt);

        this._clock.Advance(this._options.History - TimeSpan.FromDays(2));
        var now = this._clock.GetUtcNow();
        await store.PruneAsync(now - this._options.History, now, default);
        Assert.Single(await this.RowsAsync(clientId));

        this._clock.Advance(TimeSpan.FromDays(2));
        now = this._clock.GetUtcNow();
        await store.PruneAsync(now - this._options.History, now, default);
        Assert.Empty(await this.RowsAsync(clientId));
    }

    // Stores a repository that a refresh read an hour ago, with one pull request closed 40 days ago.
    private async Task<Guid> AddSourceWithAClosedPullRequestAsync(Guid clientId, Guid connectionId, string name, DateTimeOffset now)
    {
        var source = new PullRequestIndexSourceRecord
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            ConnectionId = connectionId,
            Provider = ScmProvider.Forgejo,
            HostBaseUrl = this._host,
            ProviderScopePath = this._host,
            ProviderProjectKey = "acme",
            RepositoryId = name,
            RepositoryOwner = "acme",
            RepositoryPath = $"acme/{name}",
            RepositoryName = name,
            OwnerDisplayName = "acme",
            DisplayPath = $"acme/{name}",
            Watermark = now.AddHours(-1),
            CreatedAt = now.AddDays(-60),
            RefreshedAt = now.AddHours(-1),
            NextRefreshAt = now,
        };
        source.Entries.Add(
            new PullRequestIndexEntryRecord
            {
                SourceId = source.Id,
                Number = 1,
                ExternalId = "1",
                Title = "Closed long ago",
                State = CodeReviewState.Closed,
                CreatedAt = now.AddDays(-50),
                UpdatedAt = now.AddDays(-40),
                ClosedAt = now.AddDays(-40),
            });
        await using var db = this.NewContext();
        db.PullRequestIndexSources.Add(source);
        await db.SaveChangesAsync();
        return source.Id;
    }

    private async Task<IReadOnlyList<Guid>> SourcesWithEntriesAsync(params Guid[] sourceIds)
    {
        await using var db = this.NewContext();
        return await db.PullRequestIndexEntries
            .Where(entry => sourceIds.Contains(entry.SourceId))
            .Select(entry => entry.SourceId)
            .Distinct()
            .ToListAsync();
    }

    private static PullRequestIndexItem Item(
        int number, CodeReviewState state, DateTimeOffset updatedAt, string headSha, string author = "alice", string? title = null) =>
        new(
            number,
            number.ToString(CultureInfo.InvariantCulture),
            title ?? $"Pull request {number}",
            state,
            new PullRequestIndexPerson(author, author),
            updatedAt.AddDays(-1),
            updatedAt,
            state is CodeReviewState.Merged or CodeReviewState.Closed ? updatedAt : null,
            "feature",
            "main",
            headSha,
            null,
            null,
            null);

    private static int Number(IReadOnlyList<PullRequestIndexRow> copies) => copies[0].Entry.Item.Number;

    private static ReviewJob Job(Guid clientId, ScmProvider provider, string host, DateTimeOffset submittedAt) =>
        new(
            new CodeReviewSourceContext(provider, host, "acme", "acme/shop", CodeReviewPlatformKind.PullRequest, "5"),
            Guid.NewGuid(), clientId, host, "acme", "101", 5, 1)
        {
            SubmittedAt = submittedAt,
        };

    private async Task<IReadOnlyList<Guid>> ScopeIdsAsync(Guid clientId) =>
        (Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).ScopeIds ?? []).Order().ToList();

    private static PullRequestIndexFilter Filter(IReadOnlyCollection<Guid> clientIds, int limit = 100) =>
        new(clientIds, null, null, null, null, null, null, null, limit);

    private async Task<IReadOnlyList<PullRequestIndexRow>> RowsAsync(Guid clientId) =>
        (await this.Store().QueryAsync(Filter([clientId]), default)).PullRequests.Select(copies => copies[0]).ToList();

    private async Task RefreshAsync(Guid clientId, Guid connectionId, bool classify = false)
    {
        var refresher = this.Refresher(this.Enumerator(clientId, connectionId, "shop"), classify);
        await refresher.RefreshClientAsync(clientId, default);
        await refresher.RefreshSourceAsync(Assert.Single(await this.Store().ListSourcesAsync([clientId], default)).Id, default);
    }

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UtcNow, CommentResolutionBehavior.Silent, null, null, null, true);

    private PullRequestIndexRepository Repository(Guid connectionId, string name) =>
        new(connectionId, ScmProvider.Forgejo, this._host, this._host, "acme", $"10{name.Length}", "acme", $"acme/{name}", name, "acme", $"acme/{name}");

    private PullRequestListRepository Selected(Guid scopeId, string name)
    {
        var repository = this.Repository(Guid.Empty, name);
        return new PullRequestListRepository(
            scopeId, repository.ProviderScopePath, repository.ProviderProjectKey, repository.RepositoryId, repository.RepositoryOwner,
            repository.RepositoryPath, repository.RepositoryName, repository.OwnerDisplayName, repository.DisplayPath);
    }

    private IPullRequestIndexRepositoryEnumerator Enumerator(Guid clientId, Guid connectionId, string name)
    {
        var enumerator = Substitute.For<IPullRequestIndexRepositoryEnumerator>();
        enumerator.ListAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(new PullRequestIndexEnumeration([this.Repository(connectionId, name)], null));
        return enumerator;
    }

    private PullRequestIndexRefresher Refresher(IPullRequestIndexRepositoryEnumerator enumerator, bool classify = false) =>
        new(
            this.Store(),
            enumerator,
            [this._provider],
            this._queue,
            Microsoft.Extensions.Options.Options.Create(this._options),
            this._clock,
            NullLogger<PullRequestIndexRefresher>.Instance,
            classify ? [this._classifier] : null);

    private PullRequestIndexStore Store() => new(new ContextFactory(this._dbOptions));

    private MeisterProPRDbContext NewContext() => new(this._dbOptions);

    private async Task<(Guid ClientId, Guid ConnectionId)> SeedClientAsync(string name)
    {
        var clientId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        await using var db = this.NewContext();
        db.Clients.Add(new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = name, IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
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

    private sealed class ContextFactory(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }

    // Answers the linked work items, their area paths and the team field values from dictionaries, and records the reads.
    private sealed class FakeClassifier : IPullRequestClassificationProvider
    {
        public Dictionary<int, int[]> Links { get; } = [];

        public Dictionary<int, PullRequestWorkItemArea> Areas { get; } = [];

        public Dictionary<string, PullRequestTeamArea[]> TeamAreas { get; } = [];

        public HashSet<int> FailingLinks { get; } = [];

        public List<int> LinkReads { get; } = [];

        public int TeamReads { get; private set; }

        public List<string> TeamFieldReads { get; } = [];

        public List<string?> TeamReadScopes { get; } = [];

        // Team field values of a project in one organization, keyed by "scope path|project"; they take precedence over TeamAreas.
        public Dictionary<string, PullRequestTeamArea[]> ScopedTeamAreas { get; } = [];

        // Projects whose team field is another field than the area path.
        public HashSet<string> OtherTeamFieldProjects { get; } = [];

        // Runs inside each read of team field values, before the cancellation check, so a test can let time pass there.
        public Action? OnTeamFieldRead { get; set; }

        public ScmProvider Provider => ScmProvider.Forgejo;

        public Task<IReadOnlyList<int>> ReadLinkedWorkItemsAsync(
            Guid clientId, RepositoryRef repository, ReviewDiscoveryContext context, int number, CancellationToken ct)
        {
            this.LinkReads.Add(number);
            return this.FailingLinks.Contains(number)
                ? throw new InvalidOperationException($"The work items of {number} could not be read.")
                : Task.FromResult<IReadOnlyList<int>>(this.Links.GetValueOrDefault(number) ?? []);
        }

        public Task<IReadOnlyList<PullRequestWorkItemArea>> ReadWorkItemAreasAsync(
            Guid clientId, RepositoryRef repository, ReviewDiscoveryContext context, IReadOnlyList<int> workItemIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PullRequestWorkItemArea>>(
                workItemIds.Select(this.Areas.GetValueOrDefault).OfType<PullRequestWorkItemArea>().ToList());

        public Task<IReadOnlyList<PullRequestIndexTeam>> ReadTeamsAsync(
            Guid clientId, RepositoryRef repository, ReviewDiscoveryContext context, string project, CancellationToken ct)
        {
            this.TeamReads++;
            this.TeamReadScopes.Add(context.ProviderScopePath);
            return Task.FromResult<IReadOnlyList<PullRequestIndexTeam>>(this.TeamAreasOf(context, project).Select(area => area.Team).Distinct().ToList());
        }

        public Task<PullRequestTeamFieldValues> ReadTeamFieldValuesAsync(
            Guid clientId, RepositoryRef repository, ReviewDiscoveryContext context, PullRequestIndexTeam team, CancellationToken ct)
        {
            this.TeamFieldReads.Add(team.Id);
            this.OnTeamFieldRead?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(
                this.OtherTeamFieldProjects.Contains(team.Project)
                    ? new PullRequestTeamFieldValues(false, [])
                    : new PullRequestTeamFieldValues(true, this.TeamAreasOf(context, team.Project).Where(area => area.Team == team).ToList()));
        }

        private PullRequestTeamArea[] TeamAreasOf(ReviewDiscoveryContext context, string project) =>
            this.ScopedTeamAreas.GetValueOrDefault($"{context.ProviderScopePath}|{project}") ?? this.TeamAreas.GetValueOrDefault(project) ?? [];
    }

    // Lists the items newest change first in pages of two, and stops like a provider whose sort order lets it stop
    // at the oldest update time of interest.
    private sealed class FakeIndexProvider : IPullRequestIndexProvider
    {
        private const int PageSize = 2;

        public List<PullRequestIndexItem> Items { get; } = [];

        public Dictionary<int, PullRequestIndexDetails> Details { get; } = [];

        public List<PullRequestIndexQuery> Queries { get; } = [];

        public List<int> DetailReads { get; } = [];

        public HashSet<int> FailingDetails { get; } = [];

        // Thrown by every read of build status and votes while it is set, such as a throttle refusal of the provider.
        public Exception? DetailsRefusal { get; set; }

        // Runs inside every list call, with the token of the call in CallToken.
        public Func<Task>? DuringList { get; set; }

        public CancellationToken CallToken { get; private set; }

        // Lists every open pull request on each page run, as Azure DevOps does, which has no update time for an
        // active pull request.
        public bool ListsEveryOpenPullRequest { get; set; }

        public ScmProvider Provider => ScmProvider.Forgejo;

        public async Task<PullRequestIndexPage> ListPullRequestsAsync(
            Guid clientId,
            RepositoryRef repository,
            ReviewDiscoveryContext context,
            PullRequestIndexQuery query,
            CancellationToken ct)
        {
            this.Queries.Add(query);
            this.CallToken = ct;
            if (this.DuringList is { } during)
            {
                await during();
            }

            var ordered = this.Items
                .Where(item => !query.OpenOnly || item.State is CodeReviewState.Open or CodeReviewState.Draft)
                .OrderByDescending(item => item.UpdatedAt)
                .ToList();
            var skip = query.Continuation is null ? 0 : int.Parse(query.Continuation, CultureInfo.InvariantCulture);
            var page = ordered.Skip(skip).Take(PageSize).ToList();
            var more = skip + PageSize < ordered.Count
                       && (query.OpenOnly || this.ListsEveryOpenPullRequest || page[^1].UpdatedAt >= query.UpdatedSince);
            return new PullRequestIndexPage(page, more ? (skip + PageSize).ToString(CultureInfo.InvariantCulture) : null);
        }

        public Task<PullRequestIndexDetails> GetDetailsAsync(
            Guid clientId,
            RepositoryRef repository,
            ReviewDiscoveryContext context,
            PullRequestIndexItem pullRequest,
            CancellationToken ct)
        {
            this.DetailReads.Add(pullRequest.Number);
            if (this.DetailsRefusal is { } refusal)
            {
                throw refusal;
            }

            if (this.FailingDetails.Contains(pullRequest.Number))
            {
                throw new InvalidOperationException($"The details of {pullRequest.Number} could not be read.");
            }

            return Task.FromResult(this.Details.GetValueOrDefault(pullRequest.Number) ?? new PullRequestIndexDetails(PullRequestBuildStatus.None, []));
        }
    }
}
