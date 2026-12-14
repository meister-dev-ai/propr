// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

/// <summary>The latest review and the pause of automatic reviews that the pull request list reports per client.</summary>
public sealed class PullRequestHubServiceSuppressionTests
{
    private const string Host = "https://git.example.com";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly IPullRequestIndexStore _store = Substitute.For<IPullRequestIndexStore>();
    private readonly IPullRequestReviewLookup _reviews = Substitute.For<IPullRequestReviewLookup>();
    private readonly IClientAdminService _clients = Substitute.For<IClientAdminService>();
    private readonly IPullRequestReviewSuppressionStore _suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();
    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _otherClientId = Guid.NewGuid();

    public PullRequestHubServiceSuppressionTests()
    {
        this._clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { Client(this._clientId, "Alpha"), Client(this._otherClientId, "Beta") });
        this._reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        this._reviews.GetActiveAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        this._store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestIndexClientState>());
        this._store.ListSourcesAsync(default, default).ReturnsForAnyArgs(Array.Empty<PullRequestIndexSource>());
        this._suppressions.ListAsync(default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestReviewSuppression>());
        this._store.GetFacetsAsync(default!, default, default, default).ReturnsForAnyArgs(new PullRequestHubFacets([], [], []));
    }

    [Fact]
    public async Task List_ReportsTheLatestReviewOfEachClient()
    {
        var mine = Source(this._clientId);
        var theirs = Source(this._otherClientId);
        this.Returns(this.Row(mine, "head-1"), this.Row(theirs, "head-1"));
        var running = Guid.NewGuid();
        this._reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(
            new[]
            {
                new PullRequestLatestReview(
                    this._otherClientId, ScmProvider.Forgejo, Host + "/", theirs.RepositoryId, 5, running, JobStatus.Processing, this._clock.GetUtcNow(),
                    "head-1"),
            });

        var item = Assert.Single((await this.Service().ListAsync(this.Everyone(), Query(), default)).Items);

        Assert.Null(item.Clients.Single(client => client.ClientId == this._clientId).LatestReview);
        Assert.Equal(running, item.Clients.Single(client => client.ClientId == this._otherClientId).LatestReview!.JobId);
        Assert.Equal(running, item.LatestReview!.JobId);
    }

    // The index first saw its head five minutes after the stop unless written otherwise.
    [Theory]
    [InlineData("head-1", 5, true)]
    [InlineData("HEAD-1", 5, true)]
    [InlineData(null, 5, true)]
    [InlineData("older-head", 5, false)]
    [InlineData("older-head", -5, true)]
    [InlineData("older-head", null, true)]
    public async Task List_ReportsAutomaticReviewsAsPausedWhileTheIndexShowsNoPushAfterTheStop(
        string? stoppedHead,
        int? headSeenMinutesAfterTheStop,
        bool expected)
    {
        var mine = Source(this._clientId);
        var theirs = Source(this._otherClientId);
        var seenAt = headSeenMinutesAfterTheStop is { } minutes ? this._clock.GetUtcNow().AddMinutes(minutes) : (DateTimeOffset?)null;
        this.Returns(this.Row(mine, "head-1", seenAt), this.Row(theirs, "head-1", seenAt));
        this.Suppress(mine, stoppedHead);

        var item = Assert.Single((await this.Service().ListAsync(this.Everyone(), Query(), default)).Items);

        Assert.Equal(expected, item.Clients.Single(client => client.ClientId == this._clientId).AutomaticReviewsSuppressed);
        Assert.False(item.Clients.Single(client => client.ClientId == this._otherClientId).AutomaticReviewsSuppressed);
    }

    // A user stops a job that reviews a push which the index has not read yet. The pause records the head of the job,
    // which differs from the older head in the index; the index saw its head before the stop, so the list shows the
    // pull request as paused.
    [Fact]
    public async Task List_WhenTheStoppedJobReviewedAHeadNewerThanTheIndexHead_ReportsAutomaticReviewsAsPaused()
    {
        var mine = Source(this._clientId);
        this.Returns(this.Row(mine, "index-head", this._clock.GetUtcNow().AddHours(-1)));
        this.Suppress(mine, "job-head");

        var item = Assert.Single((await this.Service().ListAsync(this.Everyone(), Query(), default)).Items);

        Assert.True(Assert.Single(item.Clients).AutomaticReviewsSuppressed);
    }

    // Once the index reads the push of the stopped job, its head equals the head of the pause.
    [Fact]
    public async Task List_WhenTheIndexReadsTheHeadOfTheStoppedJobAfterTheStop_StillReportsAutomaticReviewsAsPaused()
    {
        var mine = Source(this._clientId);
        this.Returns(this.Row(mine, "job-head", this._clock.GetUtcNow().AddMinutes(2)));
        this.Suppress(mine, "job-head");

        var item = Assert.Single((await this.Service().ListAsync(this.Everyone(), Query(), default)).Items);

        Assert.True(Assert.Single(item.Clients).AutomaticReviewsSuppressed);
    }

    [Fact]
    public async Task List_ReadsTheSuppressionsOfTheClientsOfTheUserOnly()
    {
        this.Returns(this.Row(Source(this._clientId), "head-1"));

        await this.Service().ListAsync(
            PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [this._clientId] = ClientRole.ClientUser }), Query(), default);

        await this._suppressions.Received(1).ListAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { this._clientId })), Arg.Any<CancellationToken>());
    }

    private PullRequestHubCaller Everyone() =>
        PullRequestHubCaller.WithRoles(
            new Dictionary<Guid, ClientRole> { [this._clientId] = ClientRole.ClientUser, [this._otherClientId] = ClientRole.ClientUser });

    // The store returns the copies of one pull request together, the copy with the newest change first.
    private void Returns(params PullRequestIndexRow[] copies) =>
        this._store.QueryAsync(default!, default).ReturnsForAnyArgs(new PullRequestIndexListPage([copies], 1));

    private static PullRequestHubQuery Query() => new(null, null, null, null, null, null, null, null, 100);

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UtcNow, CommentResolutionBehavior.Silent, null, null, null, true);

    private static PullRequestIndexSource Source(Guid clientId) =>
        new(
            Guid.NewGuid(), clientId, Guid.NewGuid(), ScmProvider.Forgejo, Host, Host, "acme", "acme/shop",
            "acme", "acme/shop", "shop", "acme", "acme/shop", null, null, DateTimeOffset.MaxValue, null);

    private void Suppress(PullRequestIndexSource source, string? headSha) =>
        this._suppressions.ListAsync(default!, default).ReturnsForAnyArgs(
            new[]
            {
                new PullRequestReviewSuppression(
                    new PullRequestReviewSuppressionKey(this._clientId, Host + "/", "ACME", source.RepositoryId.ToUpperInvariant(), 5),
                    headSha,
                    null,
                    this._clock.GetUtcNow()),
            });

    private PullRequestIndexRow Row(PullRequestIndexSource source, string headSha, DateTimeOffset? headSeenAt = null)
    {
        var updated = this._clock.GetUtcNow().AddMinutes(-5);
        var item = new PullRequestIndexItem(
            5, "5", "Change", CodeReviewState.Open, new PullRequestIndexPerson("alice", "alice"), updated.AddDays(-1),
            updated, null, "feature/5", "main", headSha, null, null, null);
        return new PullRequestIndexRow(source, new PullRequestIndexEntry(source.Id, item, PullRequestBuildStatus.None, [], null, null, HeadSeenAt: headSeenAt));
    }

    private PullRequestHubService Service() =>
        new(
            this._store, this._reviews, this._clients, new PullRequestIndexRefreshQueue(),
            Microsoft.Extensions.Options.Options.Create(new PullRequestIndexOptions()), this._clock,
            Substitute.For<IPullRequestListRepositoryStore>(), this._suppressions);
}
