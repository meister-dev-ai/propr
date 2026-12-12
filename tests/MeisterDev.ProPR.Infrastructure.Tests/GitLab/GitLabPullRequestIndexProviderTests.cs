// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

public sealed class GitLabPullRequestIndexProviderTests
{
    private const string ApiBase = "https://gitlab.example.com/api/v4";
    private const string MergeRequests = ApiBase + "/projects/101/merge_requests";
    private static readonly DateTimeOffset Watermark = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly ProviderHostRef _host = new(ScmProvider.GitLab, "https://gitlab.example.com");
    private readonly List<(string Uri, string? Token)> _requests = [];

    [Fact]
    public async Task ListPullRequestsAsync_FirstPage_FiltersByWatermarkAndMapsEveryState_AndAMergeInProgressStaysOpen()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequests
            ? Page(
                [
                    MergeRequest(11, "opened", "2026-11-20T10:00:00Z"),
                    MergeRequest(12, "opened", "2026-11-19T10:00:00Z", draft: true),
                    MergeRequest(13, "opened", "2026-11-18T10:00:00Z", workInProgress: true),
                    MergeRequest(14, "merged", "2026-11-17T10:00:00Z", mergedAt: "2026-11-17T09:00:00Z"),
                    MergeRequest(15, "closed", "2026-11-16T10:00:00Z", closedAt: "2026-11-16T09:00:00Z"),
                    MergeRequest(16, "locked", "2026-11-15T10:00:00Z"),
                    MergeRequest(17, "locked", "2026-11-14T10:00:00Z", draft: true),
                ],
                nextPage: "2")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        var (uri, token) = Assert.Single(this._requests, request => request.Uri.StartsWith(MergeRequests, StringComparison.Ordinal));
        Assert.Equal("glpat-index", token);
        Assert.Equal(
            "?state=all&updated_after=2026-11-01T00:00:00.000Z&order_by=updated_at&sort=desc&per_page=100&page=1",
            Uri.UnescapeDataString(new Uri(uri).Query));
        Assert.Equal(
            [
                CodeReviewState.Open, CodeReviewState.Draft, CodeReviewState.Draft, CodeReviewState.Merged, CodeReviewState.Closed,
                CodeReviewState.Open, CodeReviewState.Draft,
            ],
            page.Items.Select(item => item.State));
        Assert.Equal("2:7", page.Continuation);

        var open = page.Items[0];
        Assert.Equal(11, open.Number);
        Assert.Equal("9011", open.ExternalId);
        Assert.Equal("Change 11", open.Title);
        Assert.Equal(new PullRequestIndexPerson("alice", "Alice Example"), open.Author);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero), open.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero), open.UpdatedAt);
        Assert.Null(open.ClosedAt);
        Assert.Equal("feature/11", open.SourceBranch);
        Assert.Equal("main", open.TargetBranch);
        Assert.Equal("sha-11", open.HeadSha);
        Assert.Equal("https://gitlab.example.com/team/repo/-/merge_requests/11", open.WebUrl);
        Assert.Null(open.Reviewers);
        Assert.Null(open.ProviderRevisionId);
        Assert.Equal(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero), page.Items[3].ClosedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero), page.Items[4].ClosedAt);
    }

    [Fact]
    public async Task ListPullRequestsAsync_Continuation_RequestsTheNextPageAndEndsWithoutNextPage()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequests
            ? Page([MergeRequest(21, "opened", "2026-11-10T10:00:00Z")], nextPage: "")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, "2:100"), CancellationToken.None);

        Assert.Contains(
            this._requests, request => request.Uri.StartsWith(MergeRequests, StringComparison.Ordinal) &&
                                       request.Uri.EndsWith("&page=2", StringComparison.Ordinal));
        Assert.Single(page.Items);
        Assert.Null(page.Continuation);
    }

    [Fact]
    public async Task ListPullRequestsAsync_PageReachingPastTheWatermark_ReturnsNoContinuation()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequests
            ? Page([MergeRequest(31, "opened", "2026-11-02T10:00:00Z"), MergeRequest(32, "merged", "2026-10-30T10:00:00Z")], nextPage: "2")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.Continuation);
    }

    [Fact]
    public async Task ListPullRequestsAsync_OpenOnly_ListsOpenedMergeRequestsWithoutWatermark()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequests
            ? Page([MergeRequest(41, "opened", "2025-01-02T10:00:00Z"), MergeRequest(42, "opened", "2024-06-01T10:00:00Z", draft: true)], nextPage: "2")
            : null);

        var page = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null, OpenOnly: true), CancellationToken.None);

        var (uri, _) = Assert.Single(this._requests, request => request.Uri.StartsWith(MergeRequests, StringComparison.Ordinal));
        Assert.Equal("?state=opened&order_by=updated_at&sort=desc&per_page=100&page=1", new Uri(uri).Query);
        Assert.Equal([CodeReviewState.Open, CodeReviewState.Draft], page.Items.Select(item => item.State));
        Assert.Equal("2:2", page.Continuation);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ListPullRequestsAsync_RefusedRequest_RaisesAccessDenial(HttpStatusCode status)
    {
        var sut = this.CreateProvider(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequests
            ? new HttpResponseMessage(status)
            : null);

        var exception = await Assert.ThrowsAsync<ProviderAccessDeniedException>(() => sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None));

        Assert.Equal(status, exception.StatusCode);
    }

    [Fact]
    public async Task ListPullRequestsAsync_MissingProject_RaisesInvalidOperation()
    {
        var sut = this.CreateProvider(_ => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None));
    }

    [Fact]
    public async Task GetDetailsAsync_ReviewerStatesAndApprovals_YieldTheLatestDecisiveVote()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeRequests + "/7" => GitLabTestHelpers.CreateJsonResponse(SingleMergeRequest("running", [User("carol")])),
            MergeRequests + "/7/reviewers" => GitLabTestHelpers.CreateJsonResponse(
                new object[]
                {
                    new { user = User("alice"), state = "requested_changes" },
                    new { user = User("bob"), state = "approved" },
                    new { user = User("carol"), state = "unreviewed" },
                    new { user = User("dave"), state = "reviewed" },
                }),
            MergeRequests + "/7/approvals" => GitLabTestHelpers.CreateJsonResponse(
                new { approved_by = new object[] { new { user = User("alice") }, new { user = User("dave") }, new { user = User("erin") } } }),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        Assert.Equal(PullRequestBuildStatus.Pending, details.BuildStatus);
        Assert.Equal(
            [
                ("alice", PullRequestVote.ChangesRequested), ("bob", PullRequestVote.Approved), ("carol", PullRequestVote.None),
                ("dave", PullRequestVote.Approved), ("erin", PullRequestVote.Approved),
            ],
            details.Reviewers.Select(reviewer => (reviewer.Person.Login, reviewer.Vote)));
        Assert.Equal("Alice Example", details.Reviewers[0].Person.DisplayName);
        Assert.All(details.Reviewers, reviewer => Assert.False(reviewer.IsRequired));
        Assert.All(
            this._requests.Where(request => request.Uri.StartsWith(MergeRequests, StringComparison.Ordinal)),
            request => Assert.Equal("glpat-index", request.Token));
    }

    [Fact]
    public async Task GetDetailsAsync_WithoutReviewersEndpoint_UsesAssignedReviewersAndApprovals()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeRequests + "/7" => GitLabTestHelpers.CreateJsonResponse(SingleMergeRequest("success", [User("alice"), User("bob")])),
            MergeRequests + "/7/approvals" => GitLabTestHelpers.CreateJsonResponse(new { approved_by = new object[] { new { user = User("bob") } } }),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        Assert.Contains(this._requests, request => request.Uri == MergeRequests + "/7/reviewers");
        Assert.Equal(PullRequestBuildStatus.Succeeded, details.BuildStatus);
        Assert.Equal(
            [("alice", PullRequestVote.None), ("bob", PullRequestVote.Approved)],
            details.Reviewers.Select(reviewer => (reviewer.Person.Login, reviewer.Vote)));
    }

    [Theory]
    [InlineData("success", PullRequestBuildStatus.Succeeded)]
    [InlineData("failed", PullRequestBuildStatus.Failed)]
    [InlineData("canceled", PullRequestBuildStatus.Failed)]
    [InlineData("created", PullRequestBuildStatus.Pending)]
    [InlineData("waiting_for_resource", PullRequestBuildStatus.Pending)]
    [InlineData("preparing", PullRequestBuildStatus.Pending)]
    [InlineData("pending", PullRequestBuildStatus.Pending)]
    [InlineData("running", PullRequestBuildStatus.Pending)]
    [InlineData("scheduled", PullRequestBuildStatus.Pending)]
    [InlineData("manual", PullRequestBuildStatus.Pending)]
    [InlineData("skipped", PullRequestBuildStatus.None)]
    [InlineData(null, PullRequestBuildStatus.None)]
    public async Task GetDetailsAsync_HeadPipelineStatus_MapsToBuildStatus(string? pipelineStatus, PullRequestBuildStatus expected)
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeRequests + "/7" => GitLabTestHelpers.CreateJsonResponse(SingleMergeRequest(pipelineStatus, [])),
            MergeRequests + "/7/reviewers" => GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
            MergeRequests + "/7/approvals" => GitLabTestHelpers.CreateJsonResponse(new { approved_by = Array.Empty<object>() }),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        Assert.Equal(expected, details.BuildStatus);
        Assert.Empty(details.Reviewers);
    }

    [Fact]
    public async Task GetDetailsAsync_HeadMovedSinceTheListing_ReportsNoBuildForTheListedHead()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeRequests + "/7" => GitLabTestHelpers.CreateJsonResponse(SingleMergeRequest("success", [], sha: "sha-pushed")),
            MergeRequests + "/7/reviewers" => GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
            MergeRequests + "/7/approvals" => GitLabTestHelpers.CreateJsonResponse(new { approved_by = Array.Empty<object>() }),
            _ => null,
        });

        var details = await sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None);

        Assert.Equal(PullRequestBuildStatus.None, details.BuildStatus);
    }

    [Fact]
    public async Task GetDetailsAsync_RefusedMergeRequest_RaisesAccessDenial()
    {
        var sut = this.CreateProvider(request => request.RequestUri!.AbsoluteUri == MergeRequests + "/7"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : null);

        await Assert.ThrowsAsync<ProviderAccessDeniedException>(() =>
            sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None));
    }

    [Fact]
    public async Task GetDetailsAsync_MissingMergeRequest_RaisesInvalidOperation()
    {
        var sut = this.CreateProvider(_ => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.GetDetailsAsync(this._clientId, this.Repository(), this.Context(), Item(7), CancellationToken.None));
    }

    private GitLabPullRequestIndexProvider CreateProvider(Func<HttpRequestMessage, HttpResponseMessage?> responder)
    {
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitLab, this._host.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken, "GitLab", "glpat-index", true));
        var factory = GitLabTestHelpers.CreateHttpClientFactory(request =>
        {
            this._requests.Add(
                (request.RequestUri!.AbsoluteUri,
                    request.Headers.TryGetValues("PRIVATE-TOKEN", out var values) ? values.Single() : null));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" });
            }

            return responder(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        return new GitLabPullRequestIndexProvider(new GitLabConnectionVerifier(connections, factory), factory);
    }

    private RepositoryRef Repository() => new(this._host, "101", "team", "team/repo");

    private ReviewDiscoveryContext Context() => new(this._connectionId, this._host.HostBaseUrl);

    private static PullRequestIndexItem Item(int number) => new(
        number, "9007", "Change", CodeReviewState.Open, null, Watermark, Watermark, null, "feature", "main", "sha-7", null, null, null);

    private static HttpResponseMessage Page(object[] mergeRequests, string nextPage)
    {
        var response = GitLabTestHelpers.CreateJsonResponse(mergeRequests);
        response.Headers.TryAddWithoutValidation("X-Next-Page", nextPage);
        return response;
    }

    private static object User(string login) =>
        new { id = login.Length, username = login, name = char.ToUpperInvariant(login[0]) + login[1..] + " Example" };

    private static object MergeRequest(
        int iid, string state, string updatedAt, bool draft = false, bool workInProgress = false, string? mergedAt = null, string? closedAt = null) =>
        new
        {
            id = 9000 + iid,
            iid,
            title = $"Change {iid}",
            state,
            draft,
            work_in_progress = workInProgress,
            created_at = "2026-10-01T08:00:00Z",
            updated_at = updatedAt,
            merged_at = mergedAt,
            closed_at = closedAt,
            author = User("alice"),
            sha = $"sha-{iid}",
            source_branch = $"feature/{iid}",
            target_branch = "main",
            web_url = $"https://gitlab.example.com/team/repo/-/merge_requests/{iid}",
            reviewers = new[] { User("bob") },
        };

    private static object SingleMergeRequest(string? pipelineStatus, object[] reviewers, string sha = "sha-7") =>
        new
        {
            id = 9007,
            iid = 7,
            title = "Change 7",
            state = "opened",
            draft = false,
            created_at = "2026-10-01T08:00:00Z",
            updated_at = "2026-11-20T08:00:00Z",
            sha,
            reviewers,
            head_pipeline = pipelineStatus is null ? null : new { id = 70, status = pipelineStatus },
        };
}
