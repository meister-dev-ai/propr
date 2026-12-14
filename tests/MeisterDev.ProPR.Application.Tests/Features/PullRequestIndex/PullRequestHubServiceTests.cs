// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

public sealed class PullRequestHubServiceTests
{
    private const string Host = "https://git.example.com";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly IPullRequestIndexStore _store = Substitute.For<IPullRequestIndexStore>();
    private readonly IPullRequestReviewLookup _reviews = Substitute.For<IPullRequestReviewLookup>();
    private readonly IClientAdminService _clients = Substitute.For<IClientAdminService>();
    private readonly PullRequestIndexRefreshQueue _queue = new();
    private readonly IPullRequestListRepositoryStore _selections = Substitute.For<IPullRequestListRepositoryStore>();
    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _otherClientId = Guid.NewGuid();

    public PullRequestHubServiceTests()
    {
        this._clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { Client(this._clientId, "Alpha"), Client(this._otherClientId, "Beta") });
        this._reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        this._reviews.GetActiveAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestIndexClientState>());
        this._store.ListSourcesAsync(default, default).ReturnsForAnyArgs(Array.Empty<PullRequestIndexSource>());
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(new PullRequestIndexListPage([], 0));
        this._store.GetFacetsAsync(default!, default, default, default).ReturnsForAnyArgs(new PullRequestHubFacets([], [], []));
        this._selections.CountAsync(default!, default).ReturnsForAnyArgs(new Dictionary<Guid, int>());
    }

    [Fact]
    public async Task List_GivesTheNumberOfSelectedRepositoriesOfEachClient_AndZeroForAClientWithoutASelection()
    {
        this._selections.CountAsync(default!, default).ReturnsForAnyArgs(new Dictionary<Guid, int> { [this._clientId] = 3 });

        var list = await this.Service().ListAsync(Everyone(), Query(), default);

        Assert.Equal(3, list.Clients.Single(status => status.ClientId == this._clientId).SelectedRepositories);
        Assert.Equal(0, list.Clients.Single(status => status.ClientId == this._otherClientId).SelectedRepositories);
    }

    [Fact]
    public async Task List_ReadsOnlyTheClientsOfTheUser()
    {
        await this.Service().ListAsync(Roles(this._clientId), Query(), default);

        await this._store.Received().QueryAsync(
            Arg.Is<PullRequestIndexFilter>(filter => filter.ClientIds.SequenceEqual(new[] { this._clientId })), Arg.Any<CancellationToken>());
        await this._store.Received().GetFacetsAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { this._clientId })), null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_ForAPlatformAdministrator_ReadsOnlyTheClientsWhoseContentTheAdministratorMayRead()
    {
        var list = await this.Service().ListAsync(PullRequestHubCaller.PlatformAdministrator([this._otherClientId]), Query(), default);

        await this._store.Received().QueryAsync(
            Arg.Is<PullRequestIndexFilter>(filter => filter.ClientIds.SequenceEqual(new[] { this._otherClientId })), Arg.Any<CancellationToken>());
        Assert.Equal(new[] { this._otherClientId }, list.Clients.Select(client => client.ClientId));
    }

    [Fact]
    public async Task List_ForAClientTheUserDoesNotReach_ReturnsNothing()
    {
        var list = await this.Service().ListAsync(Roles(this._clientId), Query() with { ClientId = this._otherClientId }, default);

        Assert.Empty(list.Items);
        Assert.Empty(list.Clients);
        await this._store.DidNotReceiveWithAnyArgs().QueryAsync(default!, default);
    }

    [Fact]
    public async Task List_QueuesTheEnumerationOfANewClient_AndTheRefreshOfDueSourcesOfAKnownOne()
    {
        var now = this._clock.GetUtcNow();
        var due = Source(this._otherClientId, "acme/shop", nextRefreshAt: now.AddSeconds(-1));
        var fresh = Source(this._otherClientId, "acme/billing", nextRefreshAt: now.AddMinutes(1));
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(
            new[] { new PullRequestIndexClientState(this._otherClientId, now, now.AddMinutes(5), null, null) });
        this._store.ListSourcesAsync(default, default).ReturnsForAnyArgs(new[] { due, fresh });

        var list = await this.Service().ListAsync(Everyone(), Query(), default);

        Assert.True(this._queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, this._clientId)));
        Assert.True(this._queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Source, due.Id)));
        Assert.False(this._queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Source, fresh.Id)));
        Assert.Equal(new[] { "Alpha", "Beta" }, list.Clients.Select(status => status.ClientName));
        Assert.All(list.Clients, status => Assert.True(status.Refreshing));
        Assert.Equal(2, list.Clients.Single(status => status.ClientId == this._otherClientId).Repositories);
    }

    [Fact]
    public async Task List_CountsALeaseOfAnotherInstanceAsRefreshing_UntilTheLeaseExpires()
    {
        var now = this._clock.GetUtcNow();
        var leased = Source(this._clientId, "acme/shop", nextRefreshAt: now.AddMinutes(1)) with { LeaseUntil = now.AddMinutes(2), RefreshedAt = now };
        var expired = Source(this._otherClientId, "acme/billing", nextRefreshAt: now.AddMinutes(1)) with
        {
            LeaseUntil = now.AddSeconds(-1), RefreshedAt = now, LastFailure = "Forgejo answered 500.",
        };
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(
            new[]
            {
                new PullRequestIndexClientState(this._clientId, now, now.AddMinutes(5), null, null),
                new PullRequestIndexClientState(this._otherClientId, now, now.AddMinutes(5), null, null),
            });
        this._store.ListSourcesAsync(default, default).ReturnsForAnyArgs(new[] { leased, expired });

        var list = await this.Service().ListAsync(Everyone(), Query(), default);

        var alpha = list.Clients.Single(status => status.ClientId == this._clientId);
        var beta = list.Clients.Single(status => status.ClientId == this._otherClientId);
        Assert.True(alpha.Refreshing);
        Assert.False(beta.Refreshing);
        Assert.Equal(now, beta.RefreshedAt);
        Assert.Equal(new[] { "acme/billing: Forgejo answered 500." }, beta.Failures);
    }

    [Fact]
    public async Task List_TakesTheRefreshTimeFromTheRepositoriesReadOnce_SoARepositoryThatKeepsFailingShowsOnlyAsAFailure()
    {
        var now = this._clock.GetUtcNow();
        var read = Source(this._clientId, "acme/shop", nextRefreshAt: now.AddMinutes(1)) with { RefreshedAt = now.AddMinutes(-3) };
        var failing = Source(this._clientId, "acme/archived", nextRefreshAt: now.AddMinutes(1)) with
        {
            RefreshedAt = null, LastFailure = "The provider could not list pull requests.",
        };
        var neverRead = Source(this._otherClientId, "acme/billing", nextRefreshAt: now.AddMinutes(1)) with
        {
            RefreshedAt = null, LastFailure = "Forgejo answered 500.",
        };
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(
            new[]
            {
                new PullRequestIndexClientState(this._clientId, now, now.AddMinutes(5), null, null),
                new PullRequestIndexClientState(this._otherClientId, now, now.AddMinutes(5), null, null),
            });
        this._store.ListSourcesAsync(default, default).ReturnsForAnyArgs(new[] { read, failing, neverRead });

        var list = await this.Service().ListAsync(Everyone(), Query(), default);

        var alpha = list.Clients.Single(status => status.ClientId == this._clientId);
        var beta = list.Clients.Single(status => status.ClientId == this._otherClientId);
        Assert.Equal(now.AddMinutes(-3), alpha.RefreshedAt);
        Assert.Equal(new[] { "acme/archived: The provider could not list pull requests." }, alpha.Failures);
        Assert.Null(beta.RefreshedAt);
    }

    [Fact]
    public async Task List_ListsAtMostFiveFailuresOfAClient_AndCountsAllOfThem()
    {
        var now = this._clock.GetUtcNow();
        var sources = Enumerable.Range(1, 7)
            .Select(number => Source(this._clientId, $"acme/repo-{number}", nextRefreshAt: now.AddMinutes(1)) with
            {
                RefreshedAt = now, LastFailure = "Forgejo answered 500.",
            })
            .ToArray();
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(
            new[] { new PullRequestIndexClientState(this._clientId, now, now.AddMinutes(5), null, null) });
        this._store.ListSourcesAsync(default, default).ReturnsForAnyArgs(sources);

        var list = await this.Service().ListAsync(Roles(this._clientId), Query(), default);

        var status = Assert.Single(list.Clients);
        Assert.Equal(5, status.Failures.Count);
        Assert.Equal(7, status.FailureCount);
    }

    [Fact]
    public async Task List_ShowsTheFailedReadsOfBuildStatusAndVotes_NextToTheFailureOfTheRepository()
    {
        var now = this._clock.GetUtcNow();
        var source = Source(this._clientId, "acme/shop", nextRefreshAt: now.AddMinutes(1)) with
        {
            RefreshedAt = now,
            LastFailure = "Forgejo answered 500.",
            DetailsFailure = "Build status and votes of 2 pull requests could not be read: Forgejo answered 502.",
        };
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(
            new[] { new PullRequestIndexClientState(this._clientId, now, now.AddMinutes(5), null, null) });
        this._store.ListSourcesAsync(default, default).ReturnsForAnyArgs(new[] { source });

        var list = await this.Service().ListAsync(Roles(this._clientId), Query(), default);

        Assert.Equal(
            new[]
            {
                "acme/shop: Forgejo answered 500.",
                "acme/shop: Build status and votes of 2 pull requests could not be read: Forgejo answered 502.",
            },
            Assert.Single(list.Clients).Failures);
    }

    [Fact]
    public async Task List_CountsALeaseOfTheEnumerationAsRefreshing()
    {
        var now = this._clock.GetUtcNow();
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(
            new[] { new PullRequestIndexClientState(this._clientId, now, now.AddMinutes(5), null, null, now.AddMinutes(1)) });

        var list = await this.Service().ListAsync(Roles(this._clientId), Query(), default);

        Assert.True(Assert.Single(list.Clients).Refreshing);
        Assert.False(this._queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, this._clientId)));
    }

    [Fact]
    public async Task List_PassesTheFiltersToTheStore_AndReturnsItsTotalAndFacets()
    {
        var source = Source(this._clientId, "acme/shop");
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(new PullRequestIndexListPage([[Row(source, 1, "Fix the checkout", "alice", [])]], 7));
        var facets = new PullRequestHubFacets(["acme"], ["acme/shop"], [new PullRequestIndexPerson("alice", "alice")]);
        this._store.GetFacetsAsync(default!, default, default, default).ReturnsForAnyArgs(facets);

        var list = await this.Service().ListAsync(
            Roles(this._clientId),
            Query() with
            {
                States = [CodeReviewState.Open], Providers = [ScmProvider.Forgejo], Owner = " acme ", Repositories = [" "],
                Authors = [" alice ", "Alice", "bob"],
                Votes = [PullRequestVoteSummary.Approved], Search = " checkout ", Limit = 5000,
            },
            default);

        await this._store.Received().QueryAsync(
            Arg.Is<PullRequestIndexFilter>(filter =>
                filter.States!.SequenceEqual(new[] { CodeReviewState.Open }) &&
                filter.Providers!.SequenceEqual(new[] { ScmProvider.Forgejo }) &&
                filter.Owner == "acme" && filter.Repositories == null && filter.Authors!.SequenceEqual(new[] { "alice", "bob" }) &&
                filter.Votes!.SequenceEqual(new[] { PullRequestVoteSummary.Approved }) && filter.Search == "checkout" && filter.Limit == 1000),
            Arg.Any<CancellationToken>());
        Assert.Equal(7, list.Total);
        Assert.Same(facets, list.Facets);
        Assert.Equal(1, Number(Assert.Single(list.Items)));
    }

    [Fact]
    public async Task List_ShowsTheFirstCopyOfThePullRequest_AndEveryClientThatReachesIt()
    {
        var mine = Source(this._clientId, "acme/shop");
        var theirs = Source(this._otherClientId, "acme/shop");
        var copy = Row(theirs, 5, "Change", "alice", []);
        var merged = copy with { Entry = copy.Entry with { Item = copy.Entry.Item with { State = CodeReviewState.Merged } } };
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(new PullRequestIndexListPage([[merged, Row(mine, 5, "Change", "alice", [])]], 1));

        var item = Assert.Single((await this.Service().ListAsync(Everyone(), Query(), default)).Items);

        Assert.Equal(CodeReviewState.Merged, item.Item.State);
        Assert.Equal(new[] { "Alpha", "Beta" }, item.Clients.Select(client => client.ClientName));
    }

    [Fact]
    public async Task List_ShowsTheLatestReviewOfAnyClientThatReachesThePullRequest()
    {
        var mine = Source(this._clientId, "acme/shop");
        var theirs = Source(this._otherClientId, "acme/shop");
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestIndexListPage([[Row(mine, 5, "Change", "alice", []), Row(theirs, 5, "Change", "alice", [])]], 1));
        var newer = Guid.NewGuid();
        this._reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(
            new[]
            {
                Review(this._clientId, Host, mine.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow().AddHours(-2)),
                Review(this._otherClientId, Host, theirs.RepositoryId, newer, this._clock.GetUtcNow().AddMinutes(-5)),
            });

        var item = Assert.Single((await this.Service().ListAsync(Everyone(), Query(), default)).Items);

        Assert.Equal(newer, item.LatestReview!.JobId);
        Assert.Equal(2, item.Clients.Count);
    }

    [Fact]
    public async Task List_MatchesAReviewByProviderAndHost_AndAReviewWithoutHostByProvider()
    {
        var source = Source(this._clientId, "acme/shop");
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(new PullRequestIndexListPage([[Row(source, 5, "Change", "alice", [])]], 1));
        var withoutHost = Guid.NewGuid();
        this._reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(
            new[]
            {
                // Same repository identifier and number on another host, and on another provider: neither belongs to
                // the listed pull request, although both are newer.
                Review(this._clientId, "https://other.example.com", source.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow()),
                Review(this._clientId, Host, source.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow(), ScmProvider.GitHub),
                Review(this._clientId, null, source.RepositoryId, withoutHost, this._clock.GetUtcNow().AddHours(-1)),
            });

        var item = Assert.Single((await this.Service().ListAsync(Roles(this._clientId), Query(), default)).Items);

        Assert.Equal(withoutHost, item.LatestReview!.JobId);
    }

    // The newer review of Alpha completed while an older one still runs, so the latest review of Alpha has finished and
    // Alpha still has an active and running review. A review of Beta held by a budget is active and does not change its
    // status without an administrator. Active reviews of another number and of another host belong to other pull
    // requests.
    [Fact]
    public async Task List_ReportsTheActiveReviewsOfEachClient_BesideItsLatestReview()
    {
        var mine = Source(this._clientId, "acme/shop");
        var theirs = Source(this._otherClientId, "acme/shop");
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestIndexListPage([[Row(mine, 5, "Change", "alice", []), Row(theirs, 5, "Change", "alice", [])]], 1));
        this._reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(
            new[]
            {
                Review(this._clientId, Host, mine.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow()),
                Review(this._otherClientId, Host, theirs.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow()),
            });
        this._reviews.GetActiveAsync(default!, default!, default).ReturnsForAnyArgs(
            new[]
            {
                Review(this._clientId, Host, mine.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow().AddMinutes(-10)) with
                {
                    Status = JobStatus.Processing,
                },
                Review(this._otherClientId, Host, theirs.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow().AddMinutes(-10)) with
                {
                    Status = JobStatus.BudgetHeld,
                },
                Review(this._otherClientId, Host, theirs.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow()) with
                {
                    PullRequestNumber = 6, Status = JobStatus.Processing,
                },
                Review(this._otherClientId, "https://other.example.com", theirs.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow()) with
                {
                    Status = JobStatus.Processing,
                },
            });

        var item = Assert.Single((await this.Service().ListAsync(Everyone(), Query(), default)).Items);

        var alpha = item.Clients.Single(client => client.ClientId == this._clientId);
        var beta = item.Clients.Single(client => client.ClientId == this._otherClientId);
        Assert.Equal(JobStatus.Completed, alpha.LatestReview!.Status);
        Assert.Equal(new PullRequestReviewActivity(true, true), alpha.ReviewActivity);
        Assert.Equal(new PullRequestReviewActivity(true, false), beta.ReviewActivity);
    }

    // A review from before ProPR recorded the host of a job is on the host when its scope coordinate is the address of the
    // host or begins with it, as for the stop of the reviews. Alpha has such a pending review beside a review held by a
    // budget, so Alpha has a running review. The pending review of Beta names another host in its scope coordinate, and
    // the one without a scope coordinate names no host, so Beta has only its review held by a budget.
    [Fact]
    public async Task List_CountsAReviewWithoutARecordedHostOnlyOnTheHostOfItsScope()
    {
        var mine = Source(this._clientId, "acme/shop");
        var theirs = Source(this._otherClientId, "acme/shop");
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestIndexListPage([[Row(mine, 5, "Change", "alice", []), Row(theirs, 5, "Change", "alice", [])]], 1));

        PullRequestLatestReview Unfinished(Guid clientId, string? host, JobStatus status, string? scope = null) =>
            Review(clientId, host, "acme/shop", Guid.NewGuid(), this._clock.GetUtcNow()) with { Status = status, ProviderScopePath = scope };

        this._reviews.GetActiveAsync(default!, default!, default).ReturnsForAnyArgs(
            new[]
            {
                Unfinished(this._clientId, Host, JobStatus.BudgetHeld),
                Unfinished(this._clientId, null, JobStatus.Pending, Host + "/acme"),
                Unfinished(this._otherClientId, Host, JobStatus.BudgetHeld),
                Unfinished(this._otherClientId, null, JobStatus.Pending, "https://git.example.com.other.org/acme"),
                Unfinished(this._otherClientId, null, JobStatus.Pending),
            });

        var item = Assert.Single((await this.Service().ListAsync(Everyone(), Query(), default)).Items);

        Assert.Equal(new PullRequestReviewActivity(true, true), item.Clients.Single(client => client.ClientId == this._clientId).ReviewActivity);
        Assert.Equal(new PullRequestReviewActivity(true, false), item.Clients.Single(client => client.ClientId == this._otherClientId).ReviewActivity);
    }

    // The stop of the reviews compares the repository identifier without case and surrounding spaces, so the list counts a
    // review whose job wrote the identifier in another spelling.
    [Fact]
    public async Task List_CountsAReviewWhoseRepositoryIdentifierDiffersInCase()
    {
        var mine = Source(this._clientId, "acme/shop");
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(new PullRequestIndexListPage([[Row(mine, 5, "Change", "alice", [])]], 1));
        this._reviews.GetActiveAsync(default!, default!, default).ReturnsForAnyArgs(
            new[] { Review(this._clientId, Host, "Acme/Shop ", Guid.NewGuid(), this._clock.GetUtcNow()) with { Status = JobStatus.Processing } });

        var item = Assert.Single((await this.Service().ListAsync(Roles(this._clientId), Query(), default)).Items);

        Assert.Equal(new PullRequestReviewActivity(true, true), Assert.Single(item.Clients).ReviewActivity);
    }

    // A client without an unfinished review reports no activity.
    [Fact]
    public async Task List_ReportsNoActivity_ForAClientWhoseReviewsHaveFinished()
    {
        var mine = Source(this._clientId, "acme/shop");
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(new PullRequestIndexListPage([[Row(mine, 5, "Change", "alice", [])]], 1));
        this._reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(
            new[] { Review(this._clientId, Host, mine.RepositoryId, Guid.NewGuid(), this._clock.GetUtcNow()) });

        var item = Assert.Single((await this.Service().ListAsync(Roles(this._clientId), Query(), default)).Items);

        Assert.Equal(PullRequestReviewActivity.None, Assert.Single(item.Clients).ReviewActivity);
    }

    [Fact]
    public async Task ForceRefresh_QueuesTheClient_OrNamesWhenItIsPossibleAgain()
    {
        var now = this._clock.GetUtcNow();
        this._store.TryForceAsync(this._clientId, Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        this._store.TryForceAsync(this._otherClientId, Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(false);
        this._store.GetClientStatesAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(this._otherClientId)), Arg.Any<CancellationToken>())
            .Returns(new[] { new PullRequestIndexClientState(this._otherClientId, now, now, now.AddSeconds(-10), null) });

        var results = await this.Service().ForceRefreshAsync(Everyone(), null, default);

        Assert.Equal(2, results.Count);
        var accepted = results.Single(result => result.ClientId == this._clientId);
        Assert.True(accepted.Forced);
        Assert.Null(accepted.RetryAt);
        Assert.True(this._queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, this._clientId)));
        var refused = results.Single(result => result.ClientId == this._otherClientId);
        Assert.False(refused.Forced);
        Assert.Equal(now.AddSeconds(20), refused.RetryAt);
        Assert.False(this._queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, this._otherClientId)));
    }

    [Fact]
    public async Task ForceRefresh_OfAClientTheUserDoesNotReach_ForcesNothing()
    {
        var results = await this.Service().ForceRefreshAsync(Roles(this._clientId), this._otherClientId, default);

        Assert.Empty(results);
        await this._store.DidNotReceiveWithAnyArgs().TryForceAsync(default, default, default, default);
        Assert.False(this._queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, this._otherClientId)));
    }

    [Theory]
    [InlineData(new[] { PullRequestVote.Approved, PullRequestVote.WaitingForAuthor }, PullRequestVoteSummary.WaitingForAuthor)]
    [InlineData(new[] { PullRequestVote.ApprovedWithSuggestions, PullRequestVote.None }, PullRequestVoteSummary.Approved)]
    [InlineData(new[] { PullRequestVote.WaitingForAuthor, PullRequestVote.ChangesRequested }, PullRequestVoteSummary.ChangesRequested)]
    [InlineData(new[] { PullRequestVote.None }, PullRequestVoteSummary.None)]
    public void Summarize_LetsAChangeRequestOutweighWaitingAndWaitingOutweighAnApproval(PullRequestVote[] votes, PullRequestVoteSummary expected)
    {
        Assert.Equal(expected, PullRequestHubService.Summarize(votes.Select(Reviewer).ToList()));
    }

    private static int Number(PullRequestHubItem item) => item.Item.Number;

    private static PullRequestHubQuery Query() => new(null, null, null, null, null, null, null, null, 100);

    private static PullRequestHubCaller Roles(Guid clientId) =>
        PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [clientId] = ClientRole.ClientViewer });

    private PullRequestHubCaller Everyone() => PullRequestHubCaller.PlatformAdministrator([this._clientId, this._otherClientId]);

    private static PullRequestLatestReview Review(
        Guid clientId, string? host, string repositoryId, Guid jobId, DateTimeOffset submittedAt, ScmProvider provider = ScmProvider.Forgejo) =>
        new(clientId, provider, host, repositoryId, 5, jobId, JobStatus.Completed, submittedAt, "a1");

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UtcNow, CommentResolutionBehavior.Silent, null, null, null, true);

    private static PullRequestIndexReviewer Reviewer(PullRequestVote vote) =>
        new(new PullRequestIndexPerson($"reviewer-{vote}", $"Reviewer {vote}"), vote, false);

    [Fact]
    public async Task List_PassesTheAreaPathAndTeamToTheStore_AndShowsTheAreaPathsAndTeamsOfEveryCopy()
    {
        var payments = new PullRequestIndexTeam("t1", "Payments", "Shop");
        var web = new PullRequestIndexTeam("t2", "Web", "Shop");
        var mine = Row(Source(this._clientId, "acme/shop"), 5, "Change", "alice", []);
        var theirs = Row(Source(this._otherClientId, "acme/shop"), 5, "Change", "alice", []);

        PullRequestIndexRow Classified(PullRequestIndexRow row, string path, PullRequestIndexTeam team) =>
            row with
            {
                Entry = row.Entry with
                {
                    Classification = new PullRequestIndexClassification([path], [team], this._clock.GetUtcNow(), "a1", row.Entry.Item.UpdatedAt)
                },
            };

        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestIndexListPage(
                [[Classified(theirs, @"Shop\Web", web), Classified(mine, @"shop\web", payments), Classified(mine, @"Shop\Payments", payments)]], 1));

        var item = Assert.Single((await this.Service().ListAsync(Everyone(), Query() with { AreaPath = " Shop ", Team = "" }, default)).Items);

        await this._store.Received().QueryAsync(
            Arg.Is<PullRequestIndexFilter>(filter => filter.AreaPath == "Shop" && filter.Team == null), Arg.Any<CancellationToken>());
        Assert.Equal(new[] { @"Shop\Payments", @"Shop\Web" }, item.AreaPaths);
        Assert.Equal(new[] { payments, web }, item.Teams);
    }

    private static PullRequestIndexSource Source(Guid clientId, string path, string owner = "acme", DateTimeOffset? nextRefreshAt = null) =>
        new(
            Guid.NewGuid(), clientId, Guid.NewGuid(), ScmProvider.Forgejo, Host, Host, owner, path,
            owner, path, path.Split('/')[1], owner, path, null, null, nextRefreshAt ?? DateTimeOffset.MaxValue, null);

    private PullRequestIndexRow Row(PullRequestIndexSource source, int number, string title, string author, IReadOnlyList<PullRequestIndexReviewer> reviewers)
    {
        var updated = this._clock.GetUtcNow().AddMinutes(-number);
        var item = new PullRequestIndexItem(
            number, number.ToString(CultureInfo.InvariantCulture), title, CodeReviewState.Open, new PullRequestIndexPerson(author, author), updated.AddDays(-1),
            updated, null, $"feature/{number}", "main", "a1", null, null, null);
        return new PullRequestIndexRow(source, new PullRequestIndexEntry(source.Id, item, PullRequestBuildStatus.None, reviewers, null, null));
    }

    private PullRequestHubService Service() =>
        new(
            this._store, this._reviews, this._clients, this._queue, Microsoft.Extensions.Options.Options.Create(new PullRequestIndexOptions()), this._clock,
            this._selections);
}
