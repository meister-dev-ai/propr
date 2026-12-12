// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

public sealed class GitHubPullRequestIndexProviderTests
{
    private const string Pulls = "/repos/acme/propr/pulls";
    private const string Reviews = "/repos/acme/propr/pulls/42/reviews?per_page=100&page=1";
    private const string ReviewsPage2 = "/repos/acme/propr/pulls/42/reviews?per_page=100&page=2";
    private const string RequestedReviewers = "/repos/acme/propr/pulls/42/requested_reviewers";
    private const string CommitStatus = "/repos/acme/propr/commits/head-sha/status";
    private const string CheckRuns = "/repos/acme/propr/commits/head-sha/check-runs?per_page=100&page=1";
    private const string CheckRunsPage2 = "/repos/acme/propr/commits/head-sha/check-runs?per_page=100&page=2";

    private static readonly DateTimeOffset Newest = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("https://github.com", "https://api.github.com")]
    [InlineData("https://github.example.com", "https://github.example.com/api/v3")]
    public async Task ListPullRequestsAsync_FirstPage_RequestsAllStatesNewestChangeFirstWithConnectionToken(
        string hostBaseUrl,
        string apiBaseUrl)
    {
        var fixture = new Fixture(hostBaseUrl);
        fixture.Route(PullsQuery("all", 1), () => Json(Array.Empty<object>()));

        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest, null));

        Assert.Empty(page.Items);
        Assert.Null(page.Continuation);
        var request = Assert.Single(fixture.RepositoryRequests);
        Assert.Equal($"{apiBaseUrl}/repos/acme/propr/pulls?state=all&sort=updated&direction=desc&per_page=100&page=1", request.Uri);
        Assert.Equal("Bearer ghp_test", request.Authorization);
    }

    [Fact]
    public async Task ListPullRequestsAsync_MapsStatesTimesBranchesAndAuthor()
    {
        var fixture = new Fixture();
        var mergedAt = Newest.AddMinutes(-2);
        var closedAt = Newest.AddMinutes(-3);
        fixture.Route(
            PullsQuery("all", 1),
            () => Json(
                new[]
                {
                    PullRequest(1, Newest),
                    PullRequest(2, Newest.AddMinutes(-1), draft: true),
                    PullRequest(3, Newest.AddMinutes(-2), "closed", mergedAt: mergedAt, closedAt: mergedAt),
                    PullRequest(4, Newest.AddMinutes(-3), "closed", closedAt: closedAt),
                    PullRequest(5, Newest.AddMinutes(-4), "closed", true, closedAt: closedAt),
                }));

        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddDays(-1), null));

        Assert.Equal(
            new[] { CodeReviewState.Open, CodeReviewState.Draft, CodeReviewState.Merged, CodeReviewState.Closed, CodeReviewState.Closed },
            page.Items.Select(item => item.State));
        Assert.Equal(new DateTimeOffset?[] { null, null, mergedAt, closedAt, closedAt }, page.Items.Select(item => item.ClosedAt));
        var merged = page.Items[2];
        Assert.Equal(3, merged.Number);
        Assert.Equal("9003", merged.ExternalId);
        Assert.Equal("Change 3", merged.Title);
        Assert.Equal(new PullRequestIndexPerson("octo-author", "octo-author"), merged.Author);
        Assert.Equal(Newest.AddMinutes(-2).AddDays(-1), merged.CreatedAt);
        Assert.Equal(Newest.AddMinutes(-2), merged.UpdatedAt);
        Assert.Equal("feature/3", merged.SourceBranch);
        Assert.Equal("main", merged.TargetBranch);
        Assert.Equal("head-3", merged.HeadSha);
        Assert.Null(merged.ProviderRevisionId);
        Assert.Equal("https://github.com/acme/propr/pull/3", merged.WebUrl);
        Assert.All(page.Items, item => Assert.Null(item.Reviewers));
    }

    [Fact]
    public async Task ListPullRequestsAsync_FullPageNewerThanWatermark_ReturnsNextPage()
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 1), () => Json(FullPage(Newest), NextLink(2)));

        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddHours(-2), null));

        Assert.Equal(100, page.Items.Count);
        Assert.Equal("2", page.Continuation);
    }

    [Fact]
    public async Task ListPullRequestsAsync_ContinuedFullPageReachingWatermark_ReturnsAllItemsWithoutContinuation()
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 2), () => Json(FullPage(Newest), NextLink(3)));

        // The oldest item of the page was changed 99 minutes before the newest one, before the watermark.
        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddMinutes(-30), "2"));

        Assert.Equal(100, page.Items.Count);
        Assert.Null(page.Continuation);
        Assert.Equal(fixture.ApiBaseUrl + PullsQuery("all", 2), Assert.Single(fixture.RepositoryRequests).Uri);
    }

    [Fact]
    public async Task ListPullRequestsAsync_ShortPage_ReturnsNoContinuation()
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 1), () => Json(FullPage(Newest, 99)));

        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddDays(-1), null));

        Assert.Equal(99, page.Items.Count);
        Assert.Null(page.Continuation);
    }

    [Fact]
    public async Task ListPullRequestsAsync_ShortPageWithNextLink_ReturnsNextPage()
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 1), () => Json(FullPage(Newest, 40), NextLink(2)));

        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddDays(-1), null));

        Assert.Equal(40, page.Items.Count);
        Assert.Equal("2", page.Continuation);
    }

    [Theory]
    [InlineData(99, "2")]
    [InlineData(98, null)]
    public async Task ListPullRequestsAsync_PageWhoseOldestChangeIsAtTheWatermark_Continues_AndAnOlderOneEnds(int minutes, string? expected)
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 1), () => Json(FullPage(Newest), NextLink(2)));

        // The oldest item of the page was changed 99 minutes before the newest one.
        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddMinutes(-minutes), null));

        Assert.Equal(expected, page.Continuation);
    }

    [Fact]
    public async Task ListAndDetailReads_OfOneInstance_VerifyTheConnectionOnce()
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 1), () => Json(FullPage(Newest, 2)));
        fixture.RouteDetails();

        await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddDays(-1), null));
        await fixture.GetDetailsAsync(Item());
        await fixture.GetDetailsAsync(Item());

        Assert.Equal(1, fixture.Verifications);
        Assert.Equal(9, fixture.RepositoryRequests.Count);
    }

    [Fact]
    public async Task ListPullRequestsAsync_FullLastPageWithoutNextLink_ReturnsNoContinuation()
    {
        var fixture = new Fixture();
        fixture.Route(
            PullsQuery("all", 2),
            () => Json(FullPage(Newest), ("Link", "<https://api.github.com/repos/acme/propr/pulls?page=1>; rel=\"prev\"")));

        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddDays(-1), "2"));

        Assert.Null(page.Continuation);
    }

    [Fact]
    public async Task ListPullRequestsAsync_OpenOnly_ListsOpenPullRequestsOnEveryPageRegardlessOfWatermark()
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("open", 1), () => Json(FullPage(Newest.AddDays(-30)), NextLink(2)));
        fixture.Route(PullsQuery("open", 2), () => Json(FullPage(Newest.AddDays(-60), 3)));

        // Every open pull request is older than the watermark, which the open listing does not apply.
        var first = await fixture.ListAsync(new PullRequestIndexQuery(Newest, null, true));
        var last = await fixture.ListAsync(new PullRequestIndexQuery(Newest, first.Continuation, true));

        Assert.Equal(100, first.Items.Count);
        Assert.Equal("2", first.Continuation);
        Assert.Equal(3, last.Items.Count);
        Assert.Null(last.Continuation);
        Assert.Equal(
            new[] { fixture.ApiBaseUrl + PullsQuery("open", 1), fixture.ApiBaseUrl + PullsQuery("open", 2) },
            fixture.RepositoryRequests.Select(request => request.Uri));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ListPullRequestsAsync_DeniedRequest_ThrowsProviderDenial(HttpStatusCode status)
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 1), () => new HttpResponseMessage(status));

        var exception = await Assert.ThrowsAsync<ProviderAccessDeniedException>(() => fixture.ListAsync(new PullRequestIndexQuery(Newest, null)));

        Assert.Equal(status, exception.StatusCode);
    }

    [Fact]
    public async Task ListPullRequestsAsync_MissingRepository_ThrowsInvalidOperation()
    {
        var fixture = new Fixture();
        fixture.Route(PullsQuery("all", 1), () => new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ListAsync(new PullRequestIndexQuery(Newest, null)));
    }

    [Fact]
    public async Task ListPullRequestsAsync_AppInstallation_UsesInstallationToken()
    {
        var fixture = new Fixture(createConnection: (clientId, host) => GitHubAppTestHelpers.CreateAppInstallationConnection(clientId, host));
        fixture.Route("/app/installations/789012", () => Json(new { account = new { login = "acme-platform" } }));
        fixture.Route(
            "/app/installations/789012/access_tokens",
            () => Json(new { token = "installation-token", expires_at = DateTimeOffset.UtcNow.AddHours(1) }));
        fixture.Route(PullsQuery("all", 1), () => Json(new[] { PullRequest(1, Newest) }));

        var page = await fixture.ListAsync(new PullRequestIndexQuery(Newest.AddDays(-1), null));

        Assert.Single(page.Items);
        Assert.Equal("Bearer installation-token", Assert.Single(fixture.RepositoryRequests).Authorization);
    }

    [Fact]
    public async Task GetDetailsAsync_ReadsReviewsRequestedReviewersCommitStatusAndCheckRunsOfTheHead()
    {
        var fixture = new Fixture();
        fixture.RouteDetails();

        var details = await fixture.GetDetailsAsync(Item());

        Assert.Equal(PullRequestBuildStatus.None, details.BuildStatus);
        Assert.Empty(details.Reviewers);
        Assert.Equal(
            new[] { Reviews, RequestedReviewers, CommitStatus, CheckRuns }.Select(path => fixture.ApiBaseUrl + path),
            fixture.RepositoryRequests.Select(request => request.Uri));
        Assert.All(fixture.RepositoryRequests, request => Assert.Equal("Bearer ghp_test", request.Authorization));
    }

    [Fact]
    public async Task GetDetailsAsync_LatestDecisiveReviewOfEachReviewerWins()
    {
        var fixture = new Fixture();
        fixture.RouteDetails(
            [
                Review(1, "alice", "APPROVED"),
                Review(2, "bob", "APPROVED"),
                Review(3, "carol", "CHANGES_REQUESTED"),
                Review(4, "dave", "APPROVED"),
                Review(5, "alice", "COMMENTED"),
                Review(6, "bob", "CHANGES_REQUESTED"),
                Review(7, "carol", "APPROVED"),
                Review(8, "dave", "DISMISSED"),
                Review(9, "erin", "COMMENTED"),
                Review(10, "octo-author", "COMMENTED"),
                Review(11, "frank", "PENDING", false),
                Review(12, "Bob", "COMMENTED"),
            ],
            new
            {
                users = new[] { new { login = "gina", id = 31, type = "User" } },
                teams = new[] { new { slug = "platform", name = "Platform Team" } },
            });

        var details = await fixture.GetDetailsAsync(Item());

        Assert.Equal(
            new[]
            {
                new PullRequestIndexReviewer(new("gina", "gina"), PullRequestVote.None, false),
                new PullRequestIndexReviewer(new("acme/platform", "Platform Team"), PullRequestVote.None, false),
                new PullRequestIndexReviewer(new("alice", "alice"), PullRequestVote.Approved, false),
                new PullRequestIndexReviewer(new("bob", "bob"), PullRequestVote.ChangesRequested, false),
                new PullRequestIndexReviewer(new("carol", "carol"), PullRequestVote.Approved, false),
                new PullRequestIndexReviewer(new("dave", "dave"), PullRequestVote.None, false),
                new PullRequestIndexReviewer(new("erin", "erin"), PullRequestVote.None, false),
            },
            details.Reviewers);
    }

    [Fact]
    public async Task GetDetailsAsync_ReviewsOnSeveralPages_UsesTheLatestReviewOfTheLastPage()
    {
        var fixture = new Fixture();
        fixture.RouteDetails();
        fixture.Route(
            Reviews,
            () => Json(
                new[] { Review(1, "alice", "APPROVED") },
                ("Link", "<https://api.github.com/repos/acme/propr/pulls/42/reviews?per_page=100&page=2>; rel=\"next\"")));
        fixture.Route(ReviewsPage2, () => Json(new[] { Review(2, "alice", "CHANGES_REQUESTED") }));

        var details = await fixture.GetDetailsAsync(Item());

        var reviewer = Assert.Single(details.Reviewers);
        Assert.Equal(PullRequestVote.ChangesRequested, reviewer.Vote);
    }

    [Theory]
    [InlineData("success", 1, "completed/success", PullRequestBuildStatus.Succeeded)]
    [InlineData("success", 1, "completed/skipped", PullRequestBuildStatus.Succeeded)]
    [InlineData("success", 1, "in_progress/", PullRequestBuildStatus.Pending)]
    [InlineData("success", 1, "queued/,completed/success", PullRequestBuildStatus.Pending)]
    [InlineData("pending", 1, "completed/success", PullRequestBuildStatus.Pending)]
    [InlineData("pending", 2, "completed/failure", PullRequestBuildStatus.Failed)]
    [InlineData("failure", 1, "completed/success,in_progress/", PullRequestBuildStatus.Failed)]
    [InlineData("success", 1, "completed/timed_out", PullRequestBuildStatus.Failed)]
    [InlineData("success", 1, "completed/cancelled", PullRequestBuildStatus.Failed)]
    [InlineData("success", 1, "completed/action_required", PullRequestBuildStatus.Failed)]
    [InlineData("pending", 0, "", PullRequestBuildStatus.None)]
    [InlineData("pending", 0, "completed/skipped,completed/neutral", PullRequestBuildStatus.None)]
    [InlineData("pending", 0, "completed/skipped,completed/success", PullRequestBuildStatus.Succeeded)]
    [InlineData("pending", 0, "waiting/", PullRequestBuildStatus.Pending)]
    public async Task GetDetailsAsync_CombinesCommitStatusAndCheckRuns(
        string statusState,
        int statusCount,
        string checkRuns,
        PullRequestBuildStatus expected)
    {
        var fixture = new Fixture();
        var runs = checkRuns.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select((run, index) => CheckRun(index + 1, run.Split('/')[0], run.Split('/')[1]))
            .ToArray();
        fixture.RouteDetails(
            status: new { state = statusState, total_count = statusCount, statuses = Array.Empty<object>() },
            checkRuns: new { total_count = runs.Length, check_runs = runs });

        var details = await fixture.GetDetailsAsync(Item());

        Assert.Equal(expected, details.BuildStatus);
    }

    [Fact]
    public async Task GetDetailsAsync_CheckRunsOnSeveralPages_FindsAFailureOnTheLastPage()
    {
        var fixture = new Fixture();
        fixture.RouteDetails(
            checkRuns: new
            {
                total_count = 101,
                check_runs = Enumerable.Range(1, 100).Select(id => CheckRun(id, "completed", "success")).ToArray(),
            });
        fixture.Route(
            CheckRunsPage2,
            () => Json(new { total_count = 101, check_runs = new[] { CheckRun(101, "completed", "failure") } }));

        var details = await fixture.GetDetailsAsync(Item());

        Assert.Equal(PullRequestBuildStatus.Failed, details.BuildStatus);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task GetDetailsAsync_WithheldCheckRuns_UsesTheCommitStatusAlone(HttpStatusCode status)
    {
        var fixture = new Fixture();
        fixture.RouteDetails(status: new { state = "success", total_count = 1, statuses = Array.Empty<object>() });
        fixture.Route(CheckRuns, () => new HttpResponseMessage(status));

        var details = await fixture.GetDetailsAsync(Item());

        Assert.Equal(PullRequestBuildStatus.Succeeded, details.BuildStatus);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task GetDetailsAsync_WithheldCommitStatus_UsesTheCheckRunsAlone(HttpStatusCode status)
    {
        var fixture = new Fixture();
        fixture.RouteDetails(checkRuns: new { total_count = 1, check_runs = new[] { CheckRun(1, "in_progress", null) } });
        fixture.Route(CommitStatus, () => new HttpResponseMessage(status));

        var details = await fixture.GetDetailsAsync(Item());

        Assert.Equal(PullRequestBuildStatus.Pending, details.BuildStatus);
    }

    [Fact]
    public async Task GetDetailsAsync_ThrottledCheckRuns_ThrowsThrottle()
    {
        var fixture = new Fixture();
        fixture.RouteDetails();
        fixture.Route(
            CheckRuns,
            () =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                response.Headers.Add("x-ratelimit-remaining", "0");
                return response;
            });

        await Assert.ThrowsAsync<ProviderThrottledException>(() => fixture.GetDetailsAsync(Item()));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task GetDetailsAsync_DeniedReviewListing_ThrowsProviderDenial(HttpStatusCode status)
    {
        var fixture = new Fixture();
        fixture.RouteDetails();
        fixture.Route(Reviews, () => new HttpResponseMessage(status));

        var exception = await Assert.ThrowsAsync<ProviderAccessDeniedException>(() => fixture.GetDetailsAsync(Item()));

        Assert.Equal(status, exception.StatusCode);
    }

    [Fact]
    public async Task GetDetailsAsync_MissingPullRequest_ThrowsInvalidOperation()
    {
        var fixture = new Fixture();
        fixture.RouteDetails();
        fixture.Route(Reviews, () => new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.GetDetailsAsync(Item()));
    }

    [Fact]
    public async Task GetDetailsAsync_WithoutHeadCommit_ReportsNoBuildStatusWithoutCommitRequests()
    {
        var fixture = new Fixture();
        fixture.RouteDetails();

        var details = await fixture.GetDetailsAsync(Item(null));

        Assert.Equal(PullRequestBuildStatus.None, details.BuildStatus);
        Assert.Equal(
            new[] { Reviews, RequestedReviewers }.Select(path => fixture.ApiBaseUrl + path),
            fixture.RepositoryRequests.Select(request => request.Uri));
    }

    private static string PullsQuery(string state, int page) =>
        $"{Pulls}?state={state}&sort=updated&direction=desc&per_page=100&page={page}";

    private static (string Name, string Value) NextLink(int page) =>
        ("Link", $"<https://api.github.com/repos/acme/propr/pulls?state=all&page={page}>; rel=\"next\"");

    private static object[] FullPage(DateTimeOffset newest, int count = 100) =>
        Enumerable.Range(0, count).Select(index => PullRequest(index + 1, newest.AddMinutes(-index))).ToArray();

    private static object PullRequest(
        int number,
        DateTimeOffset updatedAt,
        string state = "open",
        bool draft = false,
        DateTimeOffset? mergedAt = null,
        DateTimeOffset? closedAt = null) => new
    {
        id = 9000 + number,
        number,
        title = $"Change {number}",
        html_url = $"https://github.com/acme/propr/pull/{number}",
        state,
        draft,
        created_at = updatedAt.AddDays(-1),
        updated_at = updatedAt,
        closed_at = closedAt,
        merged_at = mergedAt,
        user = new { login = "octo-author", id = 7, type = "User" },
        head = new { @ref = $"feature/{number}", sha = $"head-{number}" },
        @base = new { @ref = "main", sha = "base-sha" },
        requested_reviewers = Array.Empty<object>(),
    };

    private static object Review(long id, string login, string state, bool submitted = true) => new
    {
        id,
        user = new { login, id = 100 + id, type = "User" },
        state,
        body = "",
        submitted_at = submitted ? Newest.AddMinutes(id) : (DateTimeOffset?)null,
    };

    private static object CheckRun(long id, string status, string? conclusion) => new
    {
        id,
        name = $"check-{id}",
        status,
        conclusion = string.IsNullOrEmpty(conclusion) ? null : conclusion,
    };

    private static PullRequestIndexItem Item(string? headSha = "head-sha") => new(
        42,
        "4201",
        "Provider neutral index",
        CodeReviewState.Open,
        new PullRequestIndexPerson("octo-author", "octo-author"),
        Newest.AddDays(-1),
        Newest,
        null,
        "feature/index",
        "main",
        headSha,
        null,
        "https://github.com/acme/propr/pull/42",
        null);

    private static HttpResponseMessage Json<T>(T payload, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload)),
        };
        foreach (var (name, value) in headers)
        {
            response.Headers.Add(name, value);
        }

        return response;
    }

    private sealed class Fixture
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
        private readonly List<(string Uri, string? Authorization)> _requests = [];
        private readonly Guid _clientId = Guid.NewGuid();
        private readonly ReviewDiscoveryContext _context;
        private readonly RepositoryRef _repository;
        private readonly GitHubPullRequestIndexProvider _provider;

        public Fixture(
            string hostBaseUrl = "https://github.com",
            Func<Guid, ProviderHostRef, ClientScmConnectionCredentialDto>? createConnection = null)
        {
            var host = new ProviderHostRef(ScmProvider.GitHub, hostBaseUrl);
            this._repository = new RepositoryRef(host, "101", "acme", "acme/propr");
            var connection = createConnection?.Invoke(this._clientId, host) ?? new ClientScmConnectionCredentialDto(
                Guid.NewGuid(),
                this._clientId,
                ScmProvider.GitHub,
                host.HostBaseUrl,
                ScmAuthenticationKind.PersonalAccessToken,
                "GitHub",
                "ghp_test",
                true);
            this._context = new ReviewDiscoveryContext(connection.Id, host.HostBaseUrl);
            var connections = Substitute.For<IClientScmConnectionRepository>();
            connections.GetOperationalConnectionByIdAsync(this._clientId, connection.Id, Arg.Any<CancellationToken>()).Returns(connection);

            this.ApiBaseUrl = string.Equals(new Uri(hostBaseUrl).Host, "github.com", StringComparison.OrdinalIgnoreCase)
                ? "https://api.github.com"
                : hostBaseUrl + "/api/v3";
            this.Route("/user", () => Json(new { login = "meister-dev" }));

            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient("GitHubProvider").Returns(_ => new HttpClient(new Handler(this)));
            this._provider = new GitHubPullRequestIndexProvider(new GitHubConnectionVerifier(connections, factory), factory);
        }

        public string ApiBaseUrl { get; }

        /// <summary>The requests to repository endpoints, without the connection verification.</summary>
        public IReadOnlyList<(string Uri, string? Authorization)> RepositoryRequests =>
            this._requests.Where(request => request.Uri.StartsWith(this.ApiBaseUrl + "/repos/", StringComparison.Ordinal)).ToList();

        /// <summary>How often the provider read the account of the token to verify the connection.</summary>
        public int Verifications => this._requests.Count(request => request.Uri == this.ApiBaseUrl + "/user");

        public void Route(string relativeUri, Func<HttpResponseMessage> respond) => this._routes[this.ApiBaseUrl + relativeUri] = respond;

        public void RouteDetails(object[]? reviews = null, object? requested = null, object? status = null, object? checkRuns = null)
        {
            this.Route(Reviews, () => Json(reviews ?? []));
            this.Route(RequestedReviewers, () => Json(requested ?? new { users = Array.Empty<object>(), teams = Array.Empty<object>() }));
            this.Route(CommitStatus, () => Json(status ?? new { state = "pending", total_count = 0, statuses = Array.Empty<object>() }));
            this.Route(CheckRuns, () => Json(checkRuns ?? new { total_count = 0, check_runs = Array.Empty<object>() }));
        }

        public Task<PullRequestIndexPage> ListAsync(PullRequestIndexQuery query) =>
            this._provider.ListPullRequestsAsync(this._clientId, this._repository, this._context, query, CancellationToken.None);

        public Task<PullRequestIndexDetails> GetDetailsAsync(PullRequestIndexItem item) =>
            this._provider.GetDetailsAsync(this._clientId, this._repository, this._context, item, CancellationToken.None);

        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!.AbsoluteUri;
                fixture._requests.Add((uri, request.Headers.Authorization?.ToString()));
                return Task.FromResult(fixture._routes.TryGetValue(uri, out var respond) ? respond() : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }
}
