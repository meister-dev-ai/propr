// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

public sealed class ForgejoPullRequestIndexProviderTests
{
    private const string ApiBase = "https://codeberg.example.com/api/v1";
    private const string Pulls = ApiBase + "/repos/acme/propr/pulls";
    private static readonly DateTimeOffset Watermark = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly ProviderHostRef _host = new(ScmProvider.Forgejo, "https://codeberg.example.com");
    private readonly List<(string Uri, string? Authorization)> _requests = [];

    [Fact]
    public async Task ListPullRequestsAsync_FirstPage_ListsEveryStateAndContinuesByTheNextLink()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls
            ? Page(
                [
                    PullRequest(11, "open", "2026-11-20T10:00:00Z"),
                    PullRequest(12, "open", "2026-11-19T10:00:00Z", draft: true),
                    PullRequest(13, "closed", "2026-11-18T10:00:00Z", merged: true, mergedAt: "2026-11-18T09:00:00Z", closedAt: "2026-11-18T09:00:00Z"),
                    PullRequest(14, "closed", "2026-11-17T10:00:00Z", closedAt: "2026-11-17T09:00:00Z"),
                ],
                total: 120,
                nextLink: Pulls + "?limit=50&page=2&sort=recentupdate&state=all")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        var (uri, authorization) = Assert.Single(this._requests, request => request.Uri.StartsWith(Pulls, StringComparison.Ordinal));
        Assert.Equal(Pulls + "?state=all&sort=recentupdate&limit=50&page=1", uri);
        Assert.Equal("token forgejo-index", authorization);
        Assert.Equal(
            [CodeReviewState.Open, CodeReviewState.Draft, CodeReviewState.Merged, CodeReviewState.Closed],
            page.Items.Select(item => item.State));
        Assert.Equal("2:4", page.Continuation);

        var open = page.Items[0];
        Assert.Equal(11, open.Number);
        Assert.Equal("4011", open.ExternalId);
        Assert.Equal("Change 11", open.Title);
        Assert.Equal(new PullRequestIndexPerson("alice", "Alice Example"), open.Author);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero), open.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero), open.UpdatedAt);
        Assert.Null(open.ClosedAt);
        Assert.Equal("feature/11", open.SourceBranch);
        Assert.Equal("main", open.TargetBranch);
        Assert.Equal("head-11", open.HeadSha);
        Assert.Equal("https://codeberg.example.com/acme/propr/pulls/11", open.WebUrl);
        Assert.Null(open.Reviewers);
        Assert.Equal(new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.Zero), page.Items[2].ClosedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero), page.Items[3].ClosedAt);
    }

    // After a merge that deleted the source branch, Forgejo answers the head reference of the pull request in ref and
    // keeps the name of the branch in label.
    [Fact]
    public async Task ListPullRequestsAsync_MergedPullRequestWithoutItsSourceBranch_ListsTheNameOfTheBranch()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls
            ? Page(
                [
                    PullRequest(
                        13, "closed", "2026-11-18T10:00:00Z", merged: true, mergedAt: "2026-11-18T09:00:00Z",
                        closedAt: "2026-11-18T09:00:00Z", headRef: "refs/pull/13/head"),
                ],
                total: 1,
                nextLink: null)
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        Assert.Equal("feature/13", Assert.Single(page.Items).SourceBranch);
    }

    [Fact]
    public async Task ListPullRequestsAsync_ShortPageWithANextLinkAndNoTotal_ContinuesByTheNextLink()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls
            ? Page(
                [PullRequest(11, "open", "2026-11-20T10:00:00Z"), PullRequest(12, "open", "2026-11-19T10:00:00Z")],
                total: null,
                nextLink: Pulls + "?limit=50&page=2&sort=recentupdate&state=all")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        // Without the link the count of two items would end the listing, so the continuation comes from the link.
        Assert.Equal("2:2", page.Continuation);
    }

    [Theory]
    [InlineData(50, "2:50")]
    [InlineData(49, null)]
    public async Task ListPullRequestsAsync_WithoutPagingHeaders_AFullPageContinues_AndAShortPageEnds(int count, string? expected)
    {
        var pullRequests = Enumerable.Range(1, count)
            .Select(index => PullRequest(
                100 + index, "open",
                new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero).AddMinutes(-index).ToString("O", System.Globalization.CultureInfo.InvariantCulture)))
            .ToArray();
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls ? Page(pullRequests, total: null) : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        Assert.Equal(expected, page.Continuation);
    }

    [Fact]
    public async Task GetDetailsAsync_ReadsTheBuildOfTheListedHead_WhenTheHeadMovedSinceTheListing()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            Pulls + "/7" => ForgejoTestHelpers.CreateJsonResponse(SinglePullRequest("pushed-head", [])),
            Pulls + "/7/reviews?limit=50&page=1" => Total(ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()), 0),
            ApiBase + "/repos/acme/propr/commits/listed-head/status?limit=50&page=1" => Total(
                ForgejoTestHelpers.CreateJsonResponse(new { state = "", statuses = new[] { Status(1, "failure") } }), 1),
            ApiBase + "/repos/acme/propr/commits/pushed-head/status?limit=50&page=1" => Total(
                ForgejoTestHelpers.CreateJsonResponse(new { state = "", statuses = new[] { Status(2, "pending") } }), 1),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        Assert.Equal(PullRequestBuildStatus.Failed, details.BuildStatus);
        Assert.DoesNotContain(this._requests, request => request.Uri.Contains("pushed-head", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListPullRequestsAsync_LastPage_RequestsTheContinuedPageAndEnds()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls
            ? Page([PullRequest(21, "open", "2026-11-10T10:00:00Z"), PullRequest(22, "closed", "2026-11-09T10:00:00Z")], total: 52)
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, "2:50"), CancellationToken.None);

        Assert.Contains(this._requests, request => request.Uri == Pulls + "?state=all&sort=recentupdate&limit=50&page=2");
        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.Continuation);
    }

    [Fact]
    public async Task ListPullRequestsAsync_PageReachingPastTheWatermark_ReturnsNoContinuation()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls
            ? Page(
                [PullRequest(31, "open", "2026-11-02T10:00:00Z"), PullRequest(32, "closed", "2026-10-30T10:00:00Z")],
                total: 120,
                nextLink: Pulls + "?limit=50&page=2&sort=recentupdate&state=all")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.Continuation);
    }

    [Fact]
    public async Task ListPullRequestsAsync_OpenOnly_ListsOpenPullRequestsWithoutWatermark()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls
            ? Page(
                [PullRequest(41, "open", "2025-01-02T10:00:00Z"), PullRequest(42, "open", "2024-06-01T10:00:00Z", draft: true)],
                total: 60,
                nextLink: Pulls + "?limit=50&page=2&sort=recentupdate&state=open")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null, OpenOnly: true), CancellationToken.None);

        Assert.Contains(this._requests, request => request.Uri == Pulls + "?state=open&sort=recentupdate&limit=50&page=1");
        Assert.Equal([CodeReviewState.Open, CodeReviewState.Draft], page.Items.Select(item => item.State));
        Assert.Equal("2:2", page.Continuation);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ListPullRequestsAsync_RefusedRequest_RaisesAccessDenial(HttpStatusCode status)
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pulls
            ? new HttpResponseMessage(status)
            : null);

        var exception = await Assert.ThrowsAsync<ProviderAccessDeniedException>(() => sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None));

        Assert.Equal(status, exception.StatusCode);
    }

    [Fact]
    public async Task ListPullRequestsAsync_MissingRepository_RaisesInvalidOperation()
    {
        var sut = this.CreateProvider(_ => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None));
    }

    [Fact]
    public async Task GetDetailsAsync_Reviews_YieldTheLatestDecisiveVoteOfEveryReviewer()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            Pulls + "/7" => ForgejoTestHelpers.CreateJsonResponse(SinglePullRequest("fresh-head", [User("carol")])),
            Pulls + "/7/reviews?limit=50&page=1" => Total(
                ForgejoTestHelpers.CreateJsonResponse(
                    new[]
                    {
                        Review(1, "bob", "APPROVED", "2026-11-10T10:00:00Z"),
                        Review(2, "dave", "REQUEST_CHANGES", "2026-11-10T11:00:00Z"),
                        Review(3, "erin", "APPROVED", "2026-11-10T12:00:00Z"),
                        Review(4, "carol", "REQUEST_REVIEW", "2026-11-10T12:30:00Z"),
                        Review(5, "bob", "COMMENT", "2026-11-11T10:00:00Z"),
                        Review(6, "dave", "APPROVED", "2026-11-11T11:00:00Z"),
                        Review(7, "erin", "REQUEST_CHANGES", "2026-11-11T12:00:00Z"),
                        Review(8, "frank", "APPROVED", "2026-11-11T13:00:00Z", dismissed: true),
                        Review(9, "gina", "APPROVED", "2026-11-11T14:00:00Z", stale: true),
                        Review(10, "henry", "PENDING", null),
                    }),
                10),
            ApiBase + "/repos/acme/propr/commits/listed-head/status?limit=50&page=1" => Total(
                ForgejoTestHelpers.CreateJsonResponse(new { state = "pending", statuses = new[] { Status(1, "success"), Status(2, "pending") } }),
                2),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        Assert.Equal(PullRequestBuildStatus.Pending, details.BuildStatus);
        Assert.Equal(
            [
                ("carol", PullRequestVote.None), ("bob", PullRequestVote.Approved), ("dave", PullRequestVote.Approved),
                ("erin", PullRequestVote.ChangesRequested), ("frank", PullRequestVote.None), ("gina", PullRequestVote.Approved),
            ],
            details.Reviewers.Select(reviewer => (reviewer.Person.Login, reviewer.Vote)));
        Assert.Equal("Bob Example", details.Reviewers[1].Person.DisplayName);
        Assert.All(details.Reviewers, reviewer => Assert.False(reviewer.IsRequired));
        Assert.All(
            this._requests.Where(request => request.Uri.StartsWith(ApiBase + "/repos/", StringComparison.Ordinal)),
            request => Assert.Equal("token forgejo-index", request.Authorization));
    }

    [Fact]
    public async Task GetDetailsAsync_ReviewsOnSeveralPages_ReadsEveryPage()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            Pulls + "/7" => ForgejoTestHelpers.CreateJsonResponse(SinglePullRequest("fresh-head", [])),
            Pulls + "/7/reviews?limit=50&page=1" => Total(
                ForgejoTestHelpers.CreateJsonResponse(new[] { Review(1, "bob", "APPROVED", "2026-11-10T10:00:00Z") }), 2),
            Pulls + "/7/reviews?limit=50&page=2" => Total(
                ForgejoTestHelpers.CreateJsonResponse(new[] { Review(2, "bob", "REQUEST_CHANGES", "2026-11-11T10:00:00Z") }), 2),
            ApiBase + "/repos/acme/propr/commits/listed-head/status?limit=50&page=1" => Total(
                ForgejoTestHelpers.CreateJsonResponse(new { state = "", statuses = (object[]?)null }), 0),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        var reviewer = Assert.Single(details.Reviewers);
        Assert.Equal(("bob", PullRequestVote.ChangesRequested), (reviewer.Person.Login, reviewer.Vote));
        Assert.Equal(PullRequestBuildStatus.None, details.BuildStatus);
    }

    [Theory]
    [InlineData("success,failure,pending", PullRequestBuildStatus.Failed)]
    [InlineData("success,error", PullRequestBuildStatus.Failed)]
    [InlineData("warning,success", PullRequestBuildStatus.Failed)]
    [InlineData("pending,success", PullRequestBuildStatus.Pending)]
    [InlineData("success,skipped", PullRequestBuildStatus.Succeeded)]
    [InlineData("skipped", PullRequestBuildStatus.None)]
    [InlineData("", PullRequestBuildStatus.None)]
    public async Task GetDetailsAsync_CommitStatuses_CombineIntoBuildStatus(string states, PullRequestBuildStatus expected)
    {
        var statuses = states.Split(',', StringSplitOptions.RemoveEmptyEntries).Select((state, index) => Status(index + 1, state)).ToArray();
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            Pulls + "/7" => ForgejoTestHelpers.CreateJsonResponse(SinglePullRequest("fresh-head", [])),
            Pulls + "/7/reviews?limit=50&page=1" => Total(ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()), 0),
            ApiBase + "/repos/acme/propr/commits/listed-head/status?limit=50&page=1" => Total(
                ForgejoTestHelpers.CreateJsonResponse(new { state = "", statuses }), statuses.Length),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        Assert.Equal(expected, details.BuildStatus);
    }

    [Fact]
    public async Task GetDetailsAsync_RefusedPullRequest_RaisesAccessDenial()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri == Pulls + "/7"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : null);

        await Assert.ThrowsAsync<ProviderAccessDeniedException>(() =>
            sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None));
    }

    [Fact]
    public async Task GetDetailsAsync_MissingPullRequest_RaisesInvalidOperation()
    {
        var sut = this.CreateProvider(_ => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None));
    }

    private ForgejoPullRequestIndexProvider CreateProvider(Func<HttpRequestMessage, HttpResponseMessage?> responder)
    {
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.Forgejo, this._host.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken, "Forgejo", "forgejo-index", true));
        var factory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
        {
            this._requests.Add(
                (request.RequestUri!.AbsoluteUri,
                    request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" });
            }

            return responder(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        return new ForgejoPullRequestIndexProvider(new ForgejoConnectionVerifier(connections, factory), factory);
    }

    private RepositoryRef Repository() => new(this._host, "101", "acme", "acme/propr");

    private ReviewDiscoveryContext Context() => new(this._connectionId, this._host.HostBaseUrl);

    private static PullRequestIndexItem Item(int number) => new(
        number, "4007", "Change", CodeReviewState.Open, null, Watermark, Watermark, null, "feature", "main", "listed-head", null, null, null);

    private static HttpResponseMessage Page(object[] pullRequests, int? total, string? nextLink = null)
    {
        var response = ForgejoTestHelpers.CreateJsonResponse(pullRequests);
        if (total is { } count)
        {
            Total(response, count);
        }

        if (nextLink is not null)
        {
            response.Headers.TryAddWithoutValidation("Link", $"<{nextLink}>; rel=\"next\"");
        }

        return response;
    }

    private static HttpResponseMessage Total(HttpResponseMessage response, int total)
    {
        response.Headers.TryAddWithoutValidation("X-Total-Count", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    private static object User(string login) =>
        new { id = login.Length, login, full_name = char.ToUpperInvariant(login[0]) + login[1..] + " Example" };

    private static object Review(long id, string login, string state, string? submittedAt, bool dismissed = false, bool stale = false) =>
        new { id, user = User(login), state, dismissed, stale, submitted_at = submittedAt };

    private static object Status(long id, string state) => new { id, context = $"ci/{id}", status = state };

    private static object PullRequest(
        int number,
        string state,
        string updatedAt,
        bool draft = false,
        bool merged = false,
        string? mergedAt = null,
        string? closedAt = null,
        string? headRef = null) =>
        new
        {
            id = 4000 + number,
            number,
            title = $"Change {number}",
            html_url = $"https://codeberg.example.com/acme/propr/pulls/{number}",
            state,
            draft,
            merged,
            merged_at = mergedAt,
            closed_at = closedAt,
            created_at = "2026-10-01T08:00:00Z",
            updated_at = updatedAt,
            user = User("alice"),
            head = new { @ref = headRef ?? $"feature/{number}", label = $"feature/{number}", sha = $"head-{number}" },
            @base = new { @ref = "main", sha = "base-sha" },
            requested_reviewers = new[] { User("bob") },
        };

    private static object SinglePullRequest(string headSha, object[] requestedReviewers) =>
        new
        {
            id = 4007,
            number = 7,
            title = "Change 7",
            state = "open",
            draft = false,
            merged = false,
            created_at = "2026-10-01T08:00:00Z",
            updated_at = "2026-11-20T08:00:00Z",
            head = new { @ref = "feature/7", sha = headSha },
            @base = new { @ref = "main", sha = "base-sha" },
            requested_reviewers = requestedReviewers,
        };
}
