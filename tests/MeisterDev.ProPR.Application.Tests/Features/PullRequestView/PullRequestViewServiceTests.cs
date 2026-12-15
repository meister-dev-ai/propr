// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The PR view finds the clients that reach a pull request, maps legacy coordinates to the identity of the pull
///     request, reads its overview and lists its reviews, all from the pull request index and the review jobs. The index
///     store, the review reader, the client list and the stores of blocks and memory records are substitutes.
/// </summary>
public sealed class PullRequestViewServiceTests
{
    private const string Host = "https://git.example.com";

    private static readonly Guid AlphaId = Guid.Parse("0a0a0a0a-0000-4000-8000-000000000001");
    private static readonly Guid BetaId = Guid.Parse("0b0b0b0b-0000-4000-8000-000000000002");
    private static readonly Guid ConnectionId = Guid.Parse("0c0c0c0c-0000-4000-8000-000000000003");
    private static readonly Guid ScopeId = Guid.Parse("0d0d0d0d-0000-4000-8000-000000000004");

    private readonly IPullRequestIndexStore _index = Substitute.For<IPullRequestIndexStore>();
    private readonly IPullRequestViewReviewReader _reviews = Substitute.For<IPullRequestViewReviewReader>();
    private readonly IClientAdminService _clients = Substitute.For<IClientAdminService>();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IClientScmScopeRepository _scopes = Substitute.For<IClientScmScopeRepository>();
    private readonly ICrawlConfigurationRepository _crawl = Substitute.For<ICrawlConfigurationRepository>();
    private readonly IWebhookConfigurationRepository _webhooks = Substitute.For<IWebhookConfigurationRepository>();
    private readonly IThreadMemoryRepository _memories = Substitute.For<IThreadMemoryRepository>();
    private readonly IBlockedPullRequestStore _blocks = Substitute.For<IBlockedPullRequestStore>();
    private readonly IPullRequestReviewSuppressionStore _suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();

    public PullRequestViewServiceTests()
    {
        this._clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns([Client(AlphaId, "Alpha"), Client(BetaId, "Beta")]);
        this._index.FindSourcesAsync(default, default!, default).ReturnsForAnyArgs([]);
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs([]);
        this._reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([]);
        this._reviews.FindLegacyJobAsync(default, default, default, default!, default, default).ReturnsForAnyArgs((PullRequestLegacyJob?)null);
        this._reviews.ReadJobCoordinatesAsync(default, default!, default).ReturnsForAnyArgs([]);
        this._reviews.ReadWatermarkAsync(default, default!, default, default).ReturnsForAnyArgs((PrReviewWatermark?)null);
        this._reviews.ReadReviewActivityAsync(default, default!, default, default).ReturnsForAnyArgs(PullRequestReviewActivity.None);
        this._reviews.ReadJobsAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(new PullRequestViewJobPage([], PullRequestViewJobTotals.None));
        this._reviews.ReadThreadPassesAsync(default!, default!, default, default).ReturnsForAnyArgs(PullRequestViewThreadPassPage.None);
        this._reviews.ReadContributionPayloadsAsync(default, default!, default, default).ReturnsForAnyArgs(PullRequestViewContributionSamples.None);
        this._index.GetEntriesAsync(default, default!, default).ReturnsForAnyArgs(new Dictionary<int, PullRequestIndexEntry>());
        this._memories.GetDigestsForPullRequestAsync(default, default!, default!, default!, default, default, default, default)
            .ReturnsForAnyArgs(new PagedResult<ThreadMemoryDigestDto>([], 0, 1, 50));
        this._memories.FilterIdsByPullRequestAsync(default, default!, default!, default!, default, default, default!, default).ReturnsForAnyArgs([]);
        this._memories.GetDigestsByIdsAsync(default, default!, default).ReturnsForAnyArgs([]);
        this._blocks.IsBlockedAsync(default, default!, default!, default!, default, default).ReturnsForAnyArgs(false);
        this._suppressions.GetAsync(default!, default).ReturnsForAnyArgs((PullRequestReviewSuppression?)null);
        this._crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        this._webhooks.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByClientIdAsync(default, default).ReturnsForAnyArgs([]);
        this._scopes.GetByConnectionIdAsync(default, default, default).ReturnsForAnyArgs([]);
    }

    // A review job of the client at the coordinates names the host, so the index is not asked.
    [Fact]
    public async Task ResolveLegacy_TakesTheHostFromTheReviewJobOfThePullRequest()
    {
        this._reviews.FindLegacyJobAsync(AlphaId, "https://git.example.com", "acme", "acme/shop", 42, Arg.Any<CancellationToken>())
            .Returns(new PullRequestLegacyJob(ScmProvider.Forgejo, "https://git.example.com", "https://git.example.com", "acme/shop"));

        var identity = await this.Service().ResolveLegacyAsync(AlphaId, "https://git.example.com", "acme", "acme/shop", 42, default);

        Assert.Equal(new PullRequestIdentity(ScmProvider.Forgejo, Host, "acme/shop", 42), identity);
        await this._index.DidNotReceiveWithAnyArgs().FindSourcesAsync(default, default!, default);
    }

    // Review jobs written before ProPR recorded the host carry only their scope coordinate, the organization address for
    // Azure DevOps, whose authority is the host.
    [Fact]
    public async Task ResolveLegacy_TakesTheHostOfAJobWithoutHostFromItsScopeCoordinate()
    {
        this._reviews.FindLegacyJobAsync(AlphaId, "https://dev.azure.com/acme", "proj-x", "backend-service", 7, Arg.Any<CancellationToken>())
            .Returns(new PullRequestLegacyJob(ScmProvider.AzureDevOps, null, "https://dev.azure.com/acme", "backend-service"));

        var identity = await this.Service().ResolveLegacyAsync(AlphaId, "https://dev.azure.com/acme", "proj-x", "backend-service", 7, default);

        Assert.Equal(new PullRequestIdentity(ScmProvider.AzureDevOps, "https://dev.azure.com", "backend-service", 7), identity);
    }

    [Fact]
    public async Task ResolveLegacy_FallsBackToTheIndex_WhenOneHostListsThePullRequest_WithoutCase()
    {
        var source = Source(AlphaId);
        this._index.FindSourcesAsync(AlphaId, "Acme/Shop", Arg.Any<CancellationToken>()).Returns([source]);
        this.ListEntry(source);

        var identity = await this.Service().ResolveLegacyAsync(AlphaId, "HTTPS://GIT.EXAMPLE.COM/", "ACME", "Acme/Shop", 42, default);

        Assert.Equal(new PullRequestIdentity(ScmProvider.Forgejo, Host, "acme/shop", 42), identity);
    }

    // The repository identifier "7" names a repository on two hosts. Only the host whose index lists pull request 42
    // counts; when both list it, the link names no single pull request.
    [Fact]
    public async Task ResolveLegacy_UsesTheIndexOnlyWhenExactlyOneHostListsThePullRequest()
    {
        var onExample = Source(AlphaId) with { RepositoryId = "7" };
        var onOther = Source(AlphaId) with { HostBaseUrl = "https://git.other.com", ProviderScopePath = "https://git.other.com", RepositoryId = "7" };
        this._index.FindSourcesAsync(AlphaId, "7", Arg.Any<CancellationToken>()).Returns([onOther, onExample]);
        this.ListEntry(onExample);

        var single = await this.Service().ResolveLegacyAsync(AlphaId, null, null, "7", 42, default);
        this.ListEntry(onOther);
        var ambiguous = await this.Service().ResolveLegacyAsync(AlphaId, null, null, "7", 42, default);

        Assert.Equal(new PullRequestIdentity(ScmProvider.Forgejo, Host, "7", 42), single);
        Assert.Null(ambiguous);
    }

    [Fact]
    public async Task ResolveLegacy_ReportsNoMatch_ForAPullRequestThatNeitherAJobNorTheIndexKnows()
    {
        var source = Source(AlphaId);
        this._index.FindSourcesAsync(AlphaId, "acme/shop", Arg.Any<CancellationToken>())
            .Returns([source, Source(AlphaId) with { ProviderProjectKey = "other" }]);

        var unknownNumber = await this.Service().ResolveLegacyAsync(AlphaId, Host, "acme", "acme/shop", 99, default);
        this.ListEntry(source);
        var otherProject = await this.Service().ResolveLegacyAsync(AlphaId, Host, "other", "acme/shop", 42, default);

        Assert.Null(unknownNumber);
        Assert.Null(otherProject);
    }

    [Fact]
    public async Task ListClients_ForAUser_ListsOnlyTheClientsOfTheirRoles_AndOpensTheFirstByName()
    {
        this.IndexBoth();

        var list = await this.Service().ListClientsAsync(
            PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [BetaId] = ClientRole.ClientViewer }), Identity(), default);

        var client = Assert.Single(list.Clients);
        Assert.Equal(BetaId, client.ClientId);
        Assert.Equal(ClientRole.ClientViewer, client.Role);
        Assert.True(client.ContentReadable);
        Assert.Equal(BetaId, list.DefaultClientId);
        await this._index.Received().FindPullRequestAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { BetaId })), ScmProvider.Forgejo, Host, "acme/shop", 42,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListClients_ForAPlatformAdministrator_ListsEveryClient_AndOpensTheFirstReadableOne()
    {
        this.IndexBoth();

        var list = await this.Service().ListClientsAsync(PullRequestHubCaller.PlatformAdministrator([BetaId]), Identity(), default);

        Assert.Equal(new[] { "Alpha", "Beta" }, list.Clients.Select(client => client.ClientName));
        Assert.False(list.Clients[0].ContentReadable);
        Assert.True(list.Clients[1].ContentReadable);
        Assert.Equal(BetaId, list.DefaultClientId);
    }

    [Fact]
    public async Task ListClients_TakesTheCoordinatesOfAClientWithoutIndexEntryFromItsNewestReviewJob()
    {
        this._reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([Job(AlphaId, "https://git.example.com/", "Acme", "Acme/Shop")]);

        var list = await this.Service().ListClientsAsync(
            PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [AlphaId] = ClientRole.ClientUser }), Identity(), default);

        var client = Assert.Single(list.Clients);
        Assert.False(client.Indexed);
        Assert.False(client.Covered);
        Assert.Equal(("https://git.example.com/", "Acme", "Acme/Shop"), (client.ProviderScopePath, client.ProviderProjectKey, client.RepositoryId));
    }

    // The Azure DevOps job names the project by its identifier, and the index source names it by its name. The index of
    // the client has no entry for the pull request, but the source covers the repository. The review actions send the
    // coordinates of the source, which the coverage check accepts, and the overview keeps the coordinates of the job for
    // the lookups of its stored data.
    [Fact]
    public async Task ListClients_TakesTheCoordinatesOfACoveringIndexSourceWithoutEntry_AndKeepsThoseOfTheJobForItsData()
    {
        const string azureHost = "https://dev.azure.com";
        const string repositoryId = "6f1c2d3e-0000-4000-8000-00000000abcd";
        var identity = new PullRequestIdentity(ScmProvider.AzureDevOps, azureHost, repositoryId, 42);
        var source = new PullRequestIndexSource(
            Guid.NewGuid(), AlphaId, ConnectionId, ScmProvider.AzureDevOps, azureHost, $"{azureHost}/acme", "Shop", repositoryId, "Shop",
            "Shop/shop", "shop", "Shop", "Shop/shop", null, null, DateTimeOffset.MaxValue, null, ScopeIds: [ScopeId]);
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default)
            .ReturnsForAnyArgs([new PullRequestIndexMatch(source, null)]);
        this._index.FindSourcesAsync(AlphaId, repositoryId, Arg.Any<CancellationToken>()).Returns([source]);
        this._connections.GetByClientIdAsync(AlphaId, Arg.Any<CancellationToken>()).Returns([Connection(AlphaId, ScmProvider.AzureDevOps, azureHost)]);
        this._scopes.GetByConnectionIdAsync(AlphaId, ConnectionId, Arg.Any<CancellationToken>()).Returns([Scope(AlphaId)]);
        this._reviews.GetLatestJobsAsync(default!, default!, default)
            .ReturnsForAnyArgs([Job(AlphaId, $"{azureHost}/acme", "0d8a7b6c-0000-4000-8000-00000000ef01", repositoryId)]);

        var list = await this.Service().ListClientsAsync(PullRequestHubCaller.PlatformAdministrator([AlphaId]), identity, default);
        var overview = await this.Service().GetOverviewAsync(AlphaId, identity, default);

        var client = Assert.Single(list.Clients);
        Assert.Equal(($"{azureHost}/acme", "Shop", repositoryId), (client.ProviderScopePath, client.ProviderProjectKey, client.RepositoryId));
        Assert.True(client.Covered);
        Assert.NotNull(overview);
        Assert.Equal("Shop", overview.Client.ProviderProjectKey);
        Assert.Equal("0d8a7b6c-0000-4000-8000-00000000ef01", overview.ReviewCoordinates?.ProviderProjectKey);
    }

    // A client whose index lists the repository for an enabled scope on an active connection governs the pull request,
    // as for the start of a review by coordinates.
    [Fact]
    public async Task ListClients_MarksAClientThatGovernsThePullRequestThroughAnEnabledScope()
    {
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs([Match(AlphaId)]);
        this._index.FindSourcesAsync(AlphaId, "acme/shop", Arg.Any<CancellationToken>()).Returns([Source(AlphaId)]);
        this._connections.GetByClientIdAsync(AlphaId, Arg.Any<CancellationToken>()).Returns([Connection(AlphaId, ScmProvider.Forgejo, Host)]);
        this._scopes.GetByConnectionIdAsync(AlphaId, ConnectionId, Arg.Any<CancellationToken>()).Returns([Scope(AlphaId)]);

        var list = await this.Service().ListClientsAsync(PullRequestHubCaller.PlatformAdministrator([AlphaId]), Identity(), default);

        Assert.True(Assert.Single(list.Clients).Covered);
    }

    [Fact]
    public void SelectDefaultClient_FallsBackToTheFirstClient_WhenTheCallerMayReadNone()
    {
        var clients = new[]
        {
            new PullRequestViewClient(AlphaId, "Alpha", null, Host, "acme", "acme/shop", true, true, false),
            new PullRequestViewClient(BetaId, "Beta", null, Host, "acme", "acme/shop", true, true, false),
        };

        Assert.Equal(AlphaId, PullRequestViewService.SelectDefaultClient(clients));
        Assert.Null(PullRequestViewService.SelectDefaultClient([]));
    }

    [Fact]
    public async Task Overview_ReadsTheIndexEntryOfTheClient()
    {
        this.IndexBoth();

        var overview = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);

        Assert.NotNull(overview);
        Assert.Equal(PullRequestViewSource.Index, overview.Source);
        Assert.Equal("Add discount codes", overview.Title);
        Assert.Equal(CodeReviewState.Open, overview.State);
        Assert.Equal(AlphaId, overview.Client.ClientId);
        Assert.Equal("feature/discount-codes", overview.SourceBranch);
    }

    [Fact]
    public async Task Overview_DescribesThePullRequestByTheNewestReviewJob_WhenTheIndexOfTheClientDoesNotListIt()
    {
        this._reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([Job(AlphaId, Host, "acme", "acme/shop")]);

        var overview = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);

        Assert.NotNull(overview);
        Assert.Equal(PullRequestViewSource.ReviewJob, overview.Source);
        Assert.Equal("Title from the job", overview.Title);
        Assert.Null(overview.State);
        Assert.NotNull(overview.LatestReview);
    }

    // The newest review job of Alpha completed while an older one still runs. The overview reports the activity of every
    // job of the pull request in the client beside the latest review. A pull request without review jobs has no activity,
    // and the reader is not asked. The index lists the repository, so its identifier names one repository on the host, and
    // the reader compares no scope and project coordinates.
    [Fact]
    public async Task Overview_ReportsTheActivityOfEveryReviewOfThePullRequestInTheClient_BesideTheLatestReview()
    {
        this.IndexBoth();
        var withoutJobs = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);
        await this._reviews.DidNotReceiveWithAnyArgs().ReadReviewActivityAsync(default, default!, default, default);

        this._reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([Job(AlphaId, Host, "acme", "acme/shop")]);
        this._reviews.ReadReviewActivityAsync(AlphaId, Identity(), null, Arg.Any<CancellationToken>()).Returns(new PullRequestReviewActivity(true, true));

        var overview = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);

        Assert.Equal(PullRequestReviewActivity.None, withoutJobs?.ReviewActivity);
        Assert.NotNull(overview);
        Assert.Equal(JobStatus.Completed, overview.LatestReview?.Status);
        Assert.Equal(new PullRequestReviewActivity(true, true), overview.ReviewActivity);
    }

    // The index of Alpha does not list the pull request, so the newest review job describes it, and its repository
    // identifier can be a bare repository name. The activity then counts only the jobs with the scope and the project
    // coordinate of the client in the PR view, which are the coordinates that its stop sends.
    [Fact]
    public async Task Overview_ReadsTheActivityWithTheScopeAndProjectOfTheClient_WhenTheIndexDoesNotListThePullRequest()
    {
        this._reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([Job(AlphaId, Host, "acme", "acme/shop")]);
        this._reviews.ReadReviewActivityAsync(AlphaId, Identity(), new PullRequestRepositoryScope(Host, "acme"), Arg.Any<CancellationToken>())
            .Returns(new PullRequestReviewActivity(true, false));

        var overview = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);

        Assert.NotNull(overview);
        Assert.Equal(PullRequestViewSource.ReviewJob, overview.Source);
        Assert.Equal(new PullRequestReviewActivity(true, false), overview.ReviewActivity);
    }

    [Fact]
    public async Task Overview_IsMissing_ForAClientThatDoesNotReachThePullRequest()
    {
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default)
            .ReturnsForAnyArgs(call => call.Arg<IReadOnlyCollection<Guid>>().Contains(BetaId) ? [Match(BetaId)] : []);

        Assert.Null(await this.Service().GetOverviewAsync(AlphaId, Identity(), default));
    }

    // The index source spells the scope without a trailing slash, the review job with one. The block and the watermark
    // were stored under the coordinates of the job, and the stores compare coordinates exactly.
    [Fact]
    public async Task Overview_FindsTheBlockAndThePendingReviewUnderTheCoordinatesOfTheReviewJobs()
    {
        this.IndexBoth();
        var jobCoordinates = new PrCoordinates(Host + "/", "Acme", "acme/shop");
        this._reviews.ReadJobCoordinatesAsync(AlphaId, Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>()).Returns([jobCoordinates]);
        this._blocks.IsBlockedAsync(AlphaId, Host + "/", "Acme", "acme/shop", 42, Arg.Any<CancellationToken>()).Returns(true);
        this._reviews.ReadWatermarkAsync(
                AlphaId,
                Arg.Is<IReadOnlyCollection<PrCoordinates>>(coordinates =>
                    coordinates.Contains(jobCoordinates) && coordinates.Contains(new PrCoordinates(Host, "acme", "acme/shop"))),
                42,
                Arg.Any<CancellationToken>())
            .Returns(new PrReviewWatermark("pending", "reviewed", DateTimeOffset.UnixEpoch));

        var overview = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);

        Assert.NotNull(overview);
        Assert.True(overview.Blocked);
        Assert.Equal([jobCoordinates], overview.BlockedCoordinates);
        Assert.Equal("pending", overview.PendingReview?.RevisionKey);
    }

    // A block made outside the view is stored under the coordinates of a review job. The overview returns them, and
    // lifting the block under these coordinates leaves the pull request unblocked. The coordinates of the index source
    // would lift nothing, because the store compares coordinates exactly.
    [Fact]
    public async Task Overview_ReturnsTheCoordinatesOfABlock_UnderWhichItCanBeLifted()
    {
        this.IndexBoth();
        var jobCoordinates = new PrCoordinates(Host + "/", "Acme", "acme/shop");
        var stored = new HashSet<PrCoordinates> { jobCoordinates };
        this._reviews.ReadJobCoordinatesAsync(AlphaId, Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>()).Returns([jobCoordinates]);
        this._blocks.IsBlockedAsync(default, default!, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.ArgAt<Guid>(0) == AlphaId && call.ArgAt<int>(4) == 42 &&
            stored.Contains(new PrCoordinates(call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<string>(3))));
        var service = this.Service();

        var blocked = await service.GetOverviewAsync(AlphaId, Identity(), default);
        Assert.False(stored.Remove(new PrCoordinates(Host, "acme", "acme/shop")));
        foreach (var coordinates in blocked!.BlockedCoordinates)
        {
            Assert.True(stored.Remove(coordinates));
        }

        var lifted = await service.GetOverviewAsync(AlphaId, Identity(), default);

        Assert.True(blocked.Blocked);
        Assert.False(lifted!.Blocked);
        Assert.Empty(lifted.BlockedCoordinates);
    }

    // A stop recorded the coordinates of a review job, which names the project by its identifier where the index names
    // it by its name. The suppression is found under the coordinates of the job, and the head check still applies: once
    // the index has seen another head after the stop, the suppression no longer holds.
    [Fact]
    public async Task Overview_FindsASuppressionUnderTheCoordinatesOfTheReviewJobs_AndChecksItsHead()
    {
        var source = Source(AlphaId);
        var seenLater = Entry(source) with { Item = Entry(source).Item with { HeadSha = "new-head" }, HeadSeenAt = DateTimeOffset.UnixEpoch.AddHours(2) };
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default)
            .ReturnsForAnyArgs([new PullRequestIndexMatch(source, Entry(source))]);
        this._reviews.ReadJobCoordinatesAsync(AlphaId, Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns([new PrCoordinates(Host + "/", "8d5f1e0a-project-id", "acme/shop")]);
        var underJob = new PullRequestReviewSuppressionKey(AlphaId, Host, "8d5f1e0a-project-id", "acme/shop", 42);
        this._suppressions.GetAsync(underJob, Arg.Any<CancellationToken>())
            .Returns(new PullRequestReviewSuppression(underJob, "head", null, DateTimeOffset.UnixEpoch.AddHours(1)));

        var paused = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default)
            .ReturnsForAnyArgs([new PullRequestIndexMatch(source, seenLater)]);
        var resumed = await this.Service().GetOverviewAsync(AlphaId, Identity(), default);

        Assert.True(paused!.AutomaticReviewsSuppressed);
        Assert.False(resumed!.AutomaticReviewsSuppressed);
    }

    // The caller reads Alpha only. The reader is asked for the jobs and passes of Alpha, so a thread pass of Beta never
    // reaches the answer, and the totals and the clients come from the reader.
    [Fact]
    public async Task ListReviews_ReadsOnlyTheClientsTheCallerReaches_AndTakesTheTotalsFromTheReader()
    {
        this.IndexBoth();
        var pass = new PullRequestViewThreadPass(
            AlphaId,
            new PrThreadPassSummaryDto(Guid.NewGuid(), ThreadPassJobStatus.Completed, DateTimeOffset.UnixEpoch, null, 1, 10, 1, 0.01m, false),
            true);
        this._reviews.ReadThreadPassesAsync(default!, default!, default, default)
            .ReturnsForAnyArgs(new PullRequestViewThreadPassPage([pass], 73, 1.25m, true, [AlphaId]));
        this._reviews.ReadJobsAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(new PullRequestViewJobPage([], new PullRequestViewJobTotals(3, 1200, 300, [], [AlphaId], true, false)));
        var caller = PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [AlphaId] = ClientRole.ClientViewer });

        var reviews = await this.Service().ListReviewsAsync(caller, Identity(), AlphaId, 1, 20, default);

        await this._reviews.Received(1).ReadThreadPassesAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { AlphaId })), Arg.Any<PullRequestIdentity>(), 50,
            Arg.Any<CancellationToken>());
        Assert.Equal(new[] { AlphaId }, reviews.Clients.Select(client => client.ClientId));
        Assert.Equal(73, reviews.TotalThreadPasses);
        Assert.Equal(1.25m, reviews.ThreadPassTotalEstimatedCostUsd);
        Assert.True(reviews.ThreadPassCostIsApproximate);
        Assert.Equal(3, reviews.TotalJobs);
        Assert.False(reviews.BreakdownConsistent);
    }

    // The breakdown adds up to the totals, but the reader found a job whose breakdown differs from its tokens. The
    // answer takes the consistency from the per-job check of the reader.
    [Fact]
    public async Task ListReviews_TakesTheConsistencyOfTheBreakdownFromThePerJobCheckOfTheReader()
    {
        var entry = new TokenBreakdownEntry(AiConnectionModelCategory.HighEffort, "model", 150, 15);
        this._reviews.ReadJobsAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(new PullRequestViewJobPage([], new PullRequestViewJobTotals(2, 150, 15, [entry], [AlphaId], true, false)));
        var caller = PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [AlphaId] = ClientRole.ClientViewer });

        var reviews = await this.Service().ListReviewsAsync(caller, Identity(), null, 1, 20, default);

        Assert.False(reviews.BreakdownConsistent);
    }

    // The reader reports that the breakdown of a job leaves out part of its tokens, next to the priced breakdown, so the
    // cost of the jobs is approximate.
    [Fact]
    public async Task ListReviews_ReportsAnApproximateCost_WhenTheBreakdownOfAJobLeavesOutTokens()
    {
        var priced = new TokenBreakdownEntry(AiConnectionModelCategory.HighEffort, "model", 100, 10, EstimatedCostUsd: 0.5m);
        this._reviews.ReadJobsAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(new PullRequestViewJobPage([], new PullRequestViewJobTotals(2, 170, 17, [priced], [AlphaId], true, false)));
        var caller = PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [AlphaId] = ClientRole.ClientViewer });

        var reviews = await this.Service().ListReviewsAsync(caller, Identity(), null, 1, 20, default);

        Assert.Equal(0.5m, reviews.TotalEstimatedCostUsd);
        Assert.True(reviews.CostIsApproximate);
    }

    // The chat lists the reviews of the client of the conversation, although the pull request also has reviews in Beta.
    [Fact]
    public async Task ListReviews_ForTheChat_ReadsTheClientOfTheConversationOnly()
    {
        this.IndexBoth();
        this._reviews.ReadJobsAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(new PullRequestViewJobPage([], new PullRequestViewJobTotals(3, 0, 0, [], [AlphaId], true, false)));
        var reader = new ChatPullRequestReader(null!, null!, this.Service(), Substitute.For<IJobRepository>());
        var context = new ChatToolContext(
            new ChatClientContext(AlphaId, "Alpha", Guid.NewGuid(), ChatPolicy.Allowed, null), Guid.NewGuid(), ClientRole.ClientUser, null);

        var reviews = await reader.ListReviewsAsync(context, Identity(), 10, default);

        Assert.Equal(3, reviews.TotalJobs);
        await this._reviews.Received(1).ReadJobsAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { AlphaId })), Arg.Any<PullRequestIdentity>(), 0, 10,
            Arg.Any<CancellationToken>());
    }

    // The chat reads the stored result of a review of the client of the conversation, and no result of a review of another
    // client, also when the model names its identifier.
    [Fact]
    public async Task ReviewResult_ForTheChat_ComesOnlyFromAReviewOfTheClientOfTheConversation()
    {
        var jobs = Substitute.For<IJobRepository>();
        var own = new MeisterDev.ProPR.Domain.Entities.ReviewJob(Guid.NewGuid(), AlphaId, "https://dev.azure.com/org", "proj", "repo", 42, 1);
        var foreign = new MeisterDev.ProPR.Domain.Entities.ReviewJob(Guid.NewGuid(), BetaId, "https://dev.azure.com/org", "proj", "repo", 42, 1);
        var result = new ReviewResult("Summary.", [new ReviewComment("src/a.cs", 1, CommentSeverity.Warning, "A finding.")]);
        own.ApplyResult(result);
        foreign.ApplyResult(result);
        jobs.GetById(own.Id).Returns(own);
        jobs.GetById(foreign.Id).Returns(foreign);
        var reader = new ChatPullRequestReader(null!, null!, this.Service(), jobs);
        var context = new ChatToolContext(
            new ChatClientContext(AlphaId, "Alpha", Guid.NewGuid(), ChatPolicy.Allowed, null), Guid.NewGuid(), ClientRole.ClientUser, null);

        Assert.Same(result, await reader.GetReviewResultAsync(context, own.Id));
        Assert.Null(await reader.GetReviewResultAsync(context, foreign.Id));
        Assert.Null(await reader.GetReviewResultAsync(context, Guid.NewGuid()));
    }

    // A page number near the maximum of an integer reads past the last job. It does not wrap around to the first page.
    [Fact]
    public async Task ListReviews_ComputesTheOffsetOfAHugePageWithoutOverflow()
    {
        var caller = PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [AlphaId] = ClientRole.ClientViewer });

        await this.Service().ListReviewsAsync(caller, Identity(), null, int.MaxValue, 100, default);

        await this._reviews.Received(1).ReadJobsAsync(
            Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<PullRequestIdentity>(), int.MaxValue, 100, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListReviews_ReadsTheMemoryRecordsUnderTheCoordinatesOfTheIndexAndOfTheReviewJobs()
    {
        this.IndexBoth();
        this._reviews.ReadJobCoordinatesAsync(AlphaId, Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns([new PrCoordinates(Host + "/", "Acme", "acme/shop")]);
        var caller = PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [AlphaId] = ClientRole.ClientViewer });

        await this.Service().ListReviewsAsync(caller, Identity(), AlphaId, 1, 20, default);

        await this._memories.Received(1).GetDigestsForPullRequestAsync(
            AlphaId, Host, "acme", "acme/shop", 42, MemorySource.ThreadResolved, Arg.Any<int>(), Arg.Any<CancellationToken>());
        await this._memories.Received(1).GetDigestsForPullRequestAsync(
            AlphaId, Host + "/", "Acme", "acme/shop", 42, MemorySource.ThreadResolved, Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    // The selected client has more review jobs than the contributing records are read from, so the memories state the
    // number of newest jobs they come from. Without more jobs they state no limit.
    [Theory]
    [InlineData(true, 20)]
    [InlineData(false, null)]
    public async Task ListReviews_StatesTheNumberOfNewestJobsTheContributingRecordsComeFrom(bool jobsLeftOut, int? limit)
    {
        this.IndexBoth();
        this._reviews.ReadContributionPayloadsAsync(AlphaId, Arg.Any<PullRequestIdentity>(), 20, Arg.Any<CancellationToken>())
            .Returns(new PullRequestViewContributionSamples([], jobsLeftOut));
        var caller = PullRequestHubCaller.WithRoles(new Dictionary<Guid, ClientRole> { [AlphaId] = ClientRole.ClientViewer });

        var reviews = await this.Service().ListReviewsAsync(caller, Identity(), AlphaId, 1, 20, default);

        Assert.Equal(limit, reviews.Memories?.ContributionsLimitedToNewestJobs);
    }

    private static PullRequestIdentity Identity() => new(ScmProvider.Forgejo, Host, "acme/shop", 42);

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UnixEpoch, CommentResolutionBehavior.Silent, null, null, null, true);

    private static PullRequestIndexSource Source(Guid clientId) => new(
        Guid.NewGuid(), clientId, ConnectionId, ScmProvider.Forgejo, Host, Host, "acme", "acme/shop", "acme", "acme/shop", "shop", "acme",
        "acme/shop", null, null, DateTimeOffset.MaxValue, null, ScopeIds: [ScopeId]);

    private static PullRequestIndexEntry Entry(PullRequestIndexSource source) => new(
        source.Id,
        new PullRequestIndexItem(
            42, "42", "Add discount codes", CodeReviewState.Open, new PullRequestIndexPerson("bob", "Bob"), DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, null, "feature/discount-codes", "main", "head", null, $"{Host}/acme/shop/pulls/42", null),
        PullRequestBuildStatus.None,
        [],
        null,
        null);

    private static PullRequestViewJobReference Job(Guid clientId, string scope, string project, string repository) => new(
        clientId, Guid.NewGuid(), JobStatus.Completed, DateTimeOffset.UnixEpoch, "head", scope, project, repository, "Title from the job",
        "feature/discount-codes", "main", "shop", "bob", "Bob");

    private static ClientScmConnectionDto Connection(Guid clientId, ScmProvider provider, string host) => new(
        ConnectionId, clientId, provider, host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Connection", true, "verified", null,
        null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static ClientScmScopeDto Scope(Guid clientId) => new(
        ScopeId, clientId, ConnectionId, "organization", "acme", "acme", "Acme", "verified", true, null, null, DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch);

    // The entry belongs to the source it comes with, as in the index store.
    private static PullRequestIndexMatch Match(Guid clientId)
    {
        var source = Source(clientId);
        return new PullRequestIndexMatch(source, Entry(source));
    }

    private void IndexBoth() =>
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<IReadOnlyCollection<Guid>>().Select(Match).ToList());

    private void ListEntry(PullRequestIndexSource source) =>
        this._index.GetEntriesAsync(source.Id, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PullRequestIndexEntry> { [42] = Entry(source) });

    private PullRequestViewService Service()
    {
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var coverage = new PullRequestCoverageResolver(this._crawl, this._webhooks, registry, this._index, this._connections, this._scopes);
        return new PullRequestViewService(this._index, this._reviews, this._clients, coverage, this._memories, this._suppressions, this._blocks);
    }
}
