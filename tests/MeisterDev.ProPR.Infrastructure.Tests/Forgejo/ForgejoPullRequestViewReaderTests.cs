// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

public sealed partial class ForgejoPullRequestViewReaderTests
{
    private const string HostBaseUrl = "https://forgejo.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v1";
    private const string Repository = ApiBase + "/repositories/55";
    private const string Repo = ApiBase + "/repos/team/repo";
    private const string Pull = Repo + "/pulls/7";
    private const string Token = "forgejo-view";
    private const string Reviewed = "1111111111111111111111111111111111111111";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(string Uri, string? Authorization)> _requests = [];
    private Func<HttpResponseMessage>? _userResponse;

    public ForgejoPullRequestViewReaderTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.Forgejo, HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken, "Forgejo", Token, true));
    }

    [Fact]
    public async Task ReadOverviewAsync_OpenPullRequest_ReturnsItsOverviewAndTheReferencedIssuesWithTheirState()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(title: "Fix #3", body: "Also touches #4 and #5.", mergeBase: "merge-base-sha")),
            Repo + "/issues/3" => ForgejoTestHelpers.CreateJsonResponse(
                new { number = 3, title = "Parser fails", body = "Steps", state = "open", html_url = HostBaseUrl + "/team/repo/issues/3" }),
            Repo + "/issues/4" => ForgejoTestHelpers.CreateJsonResponse(
                new { number = 4, title = "Old crash", body = "", state = "closed", html_url = HostBaseUrl + "/team/repo/issues/4" }),
            _ => null,
        });

        var overview = await sut.ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal("Fix #3", overview.Title);
        Assert.Equal("Also touches #4 and #5.", overview.Description);
        Assert.Equal(CodeReviewState.Open, overview.State);

        // Forgejo names no full name for this author, so the login stands in for it.
        Assert.Equal(new PullRequestIndexPerson("alice", "alice"), overview.Author);
        Assert.Equal("feature/parser", overview.SourceBranch);
        Assert.Equal("main", overview.TargetBranch);
        Assert.Equal(HostBaseUrl + "/team/repo/pulls/7", overview.WebUrl);
        Assert.Equal(new PullRequestViewRevision("head-sha", "merge-base-sha"), overview.Revision);

        // The reference to #5 resolves to no issue and is left out.
        Assert.Equal(
            [
                new PullRequestViewLinkedItem("3", "Issue", "Parser fails", "open", HostBaseUrl + "/team/repo/issues/3"),
                new PullRequestViewLinkedItem("4", "Issue", "Old crash", "closed", HostBaseUrl + "/team/repo/issues/4"),
            ],
            overview.LinkedItems);
        Assert.All(this._requests, request => Assert.Equal("token " + Token, request.Authorization));
        await this._connections.DidNotReceiveWithAnyArgs().GetOperationalConnectionAsync(default, default!, default);
    }

    // After a merge that deleted the source branch, Forgejo answers the head reference of the pull request in ref and
    // keeps the name of the branch in label.
    [Fact]
    public async Task ReadOverviewAsync_PullRequestWithoutItsSourceBranch_ShowsTheNameOfTheBranch()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pull
            ? ForgejoTestHelpers.CreateJsonResponse(PullRequest(headRef: "refs/pull/7/head"))
            : null);

        var overview = await sut.ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal("feature/parser", overview.SourceBranch);
    }

    [Fact]
    public async Task ReadOverviewAsync_WithoutMergeBase_UsesTheBaseCommit()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pull
            ? ForgejoTestHelpers.CreateJsonResponse(PullRequest(mergeBase: null))
            : null);

        var overview = await sut.ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), overview.Revision);
        Assert.Empty(overview.LinkedItems);
    }

    [Theory]
    [InlineData("open", false, false, CodeReviewState.Open)]
    [InlineData("open", true, false, CodeReviewState.Draft)]
    [InlineData("closed", false, true, CodeReviewState.Merged)]
    [InlineData("closed", false, false, CodeReviewState.Closed)]
    public void MapState_ForgejoState_MapsToTheStateOfThePrView(string state, bool draft, bool merged, CodeReviewState expected)
    {
        var pullRequest = new ForgejoPullRequestViewReader.PullRequestResponse("Title", null, state, draft, merged, null, null, null, null, null, null);

        Assert.Equal(expected, ForgejoPullRequestViewReader.MapState(pullRequest));
    }

    [Fact]
    public async Task ReadOverviewAsync_AnswerForAnotherRepository_IsNotFound()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pull
            ? ForgejoTestHelpers.CreateJsonResponse(PullRequest(baseRepositoryId: 99))
            : null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, exception.Failure);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, PullRequestViewReadFailure.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    [InlineData(HttpStatusCode.Forbidden, PullRequestViewReadFailure.Refused)]
    [InlineData(HttpStatusCode.TooManyRequests, PullRequestViewReadFailure.Throttled)]
    [InlineData(HttpStatusCode.BadGateway, PullRequestViewReadFailure.Failed)]
    public async Task ReadOverviewAsync_FailedAnswer_RaisesTheMatchingFailure(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Pull
            ? new HttpResponseMessage(status) { Content = new StringContent("{\"message\":\"secret detail\"}") }
            : null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
        Assert.DoesNotContain("secret detail", exception.Message, StringComparison.Ordinal);
    }

    // A linked issue that Forgejo throttles or fails to answer fails the overview, so an incomplete list never counts as
    // the linked issues. An issue that Forgejo does not know is left out, as in the first test.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, PullRequestViewReadFailure.Throttled)]
    [InlineData(HttpStatusCode.InternalServerError, PullRequestViewReadFailure.Failed)]
    public async Task ReadOverviewAsync_FailedIssueLookup_RaisesTheMatchingFailure(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(title: "Fix #3", body: "Also #4.")),
            Repo + "/issues/3" => ForgejoTestHelpers.CreateJsonResponse(new { number = 3, title = "Parser fails", state = "open" }),
            Repo + "/issues/4" => new HttpResponseMessage(status),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
    }

    [Fact]
    public async Task ReadOverviewAsync_NetworkErrorOnAnIssueLookup_IsAFailedRead()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(title: "Fix #3")),
            Repo + "/issues/3" => throw new HttpRequestException("The connection was reset."),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, exception.Failure);
    }

    // The overview resolves every distinct reference up to 100, past the 20 that the lookup for a review resolves.
    [Fact]
    public async Task ReadOverviewAsync_ResolvesEveryDistinctReferenceUpToOneHundred()
    {
        var body = string.Join(' ', Enumerable.Range(1, 105).Select(number => $"#{number}"));
        var sut = this.CreateReader(request =>
        {
            var path = request.RequestUri!.GetLeftPart(UriPartial.Path);
            if (path == Pull)
            {
                return ForgejoTestHelpers.CreateJsonResponse(PullRequest(title: "Many", body: body + " #21"));
            }

            return path.StartsWith(Repo + "/issues/", StringComparison.Ordinal)
                ? ForgejoTestHelpers.CreateJsonResponse(
                    new { number = int.Parse(path[(Repo.Length + 8)..], CultureInfo.InvariantCulture), title = "Issue", state = "open" })
                : null;
        });

        var overview = await sut.ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal(Enumerable.Range(1, 100).Select(number => number.ToString(CultureInfo.InvariantCulture)), overview.LinkedItems.Select(item => item.Key));
        Assert.Equal(100, this._requests.Count(request => request.Uri.StartsWith(Repo + "/issues/", StringComparison.Ordinal)));
    }

    // The lookup for a review stays fail-soft and resolves at most 20 references: a failed issue is left out, and the
    // review goes on with the others.
    [Fact]
    public async Task DiscoverLinkedItemsAsync_ForAReview_LeavesOutAFailedIssue_AndResolvesTwentyReferences()
    {
        this._connections.GetOperationalConnectionAsync(this._clientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.Forgejo, HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "Forgejo", Token,
                    true));
        var lookups = 0;
        var factory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
        {
            var path = request.RequestUri!.GetLeftPart(UriPartial.Path);
            if (!path.StartsWith(Repo + "/issues/", StringComparison.Ordinal))
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { login = "propr-bot" });
            }

            lookups++;
            return path == Repo + "/issues/3"
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : ForgejoTestHelpers.CreateJsonResponse(
                    new { number = int.Parse(path[(Repo.Length + 8)..], CultureInfo.InvariantCulture), title = "Issue", state = "open" });
        });
        var provider = new ForgejoLinkedItemProvider(
            new ForgejoConnectionVerifier(this._connections, factory), factory, NullLogger<ForgejoLinkedItemProvider>.Instance);
        var description = string.Join(' ', Enumerable.Range(1, 25).Select(number => $"#{number}"));

        var items = await provider.DiscoverLinkedItemsAsync(
            this._clientId, new PullRequest(HostBaseUrl, "team", "team/repo", "repo", 7, 1, "Many", description, "feature", "main", []));

        Assert.Equal(20, lookups);
        Assert.Equal(19, items.Count);
        Assert.DoesNotContain(items, item => item.ProviderKey == "3");
    }

    [Fact]
    public async Task ReadOverviewAsync_UnknownRepository_IsNotFound()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == Repository
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : ForgejoTestHelpers.CreateJsonResponse(PullRequest()));

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, exception.Failure);
        Assert.DoesNotContain(this._requests, request => request.Uri.StartsWith(Pull, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadOverviewAsync_UnavailableConnection_IsRefusedWithoutAnyRequest()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns((ClientScmConnectionCredentialDto?)null);
        var sut = this.CreateReader(_ => null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, exception.Failure);
        Assert.Empty(this._requests);
    }

    [Fact]
    public async Task ReadConversationAsync_ReviewsAndComments_MapToFileThreadsReviewSummariesAndGeneralComments()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => Paged(
                4,
                Review(1, "propr-bot", "## Review summary", "COMMENT", commentsCount: 2, submittedAt: "2026-11-02T09:00:00Z"),
                Review(2, "alice", "", "APPROVED", commentsCount: 1, submittedAt: "2026-11-02T10:00:00Z"),
                Review(3, "carol", "Draft notes", "PENDING", commentsCount: 1, submittedAt: null),
                Review(4, "dave", "Looks good", "APPROVED", commentsCount: 0, submittedAt: "2026-11-02T12:00:00Z", dismissed: true)),
            Pull + "/reviews/1/comments" => ForgejoTestHelpers.CreateJsonResponse(
                new[]
                {
                    ReviewComment(101, "propr-bot", "src/Parser.cs", position: 10, originalPosition: 0, createdAt: "2026-11-02T09:00:00Z", resolver: "alice"),
                    ReviewComment(102, "propr-bot", "src/Old.cs", position: 0, originalPosition: 5, createdAt: "2026-11-02T09:00:01Z"),
                }),
            Pull + "/reviews/2/comments" => ForgejoTestHelpers.CreateJsonResponse(
                new[]
                {
                    ReviewComment(103, "alice", "src/Parser.cs", position: 10, originalPosition: 0, createdAt: "2026-11-02T10:00:00Z", resolver: "alice"),
                }),
            Repo + "/issues/7/comments" => Paged(
                1,
                new
                {
                    id = 201,
                    user = new { login = "erin", full_name = "Erin Example" },
                    body = "Posted for ProPR",
                    created_at = "2026-11-02T08:00:00Z",
                    updated_at = "2026-11-02T08:30:00Z",
                }),
            _ => null,
        });
        var jobId = Guid.NewGuid();
        var ownership = ThreadOwnershipResolver.Create(
            [new PostedCommentOriginRow(null, "201", jobId)], ThreadOwnerIdentity.None, ProviderCommentIdScope.PullRequest);

        var conversation = await sut.ReadConversationAsync(this.Target(), ownership, CancellationToken.None);

        // The comments of a pending review, and of a review without comments, are not requested.
        Assert.DoesNotContain(this._requests, request => request.Uri.Contains("/reviews/3/comments", StringComparison.Ordinal));
        Assert.DoesNotContain(this._requests, request => request.Uri.Contains("/reviews/4/comments", StringComparison.Ordinal));
        Assert.Equal("propr-bot", ownership.Identity.Login);
        Assert.Equal(
            ["comment-201", "file:src/Parser.cs:10:101", "review-1", "file:src/Old.cs:old:5:102", "review-2", "review-4"],
            conversation.Threads.Select(thread => thread.ThreadId));

        // A comment that ProPR posted under another account is recognized by its recorded provenance.
        var general = conversation.Threads[0];
        Assert.Equal(PullRequestViewThreadKind.General, general.Kind);
        Assert.Null(general.ProviderThreadId);
        Assert.Null(general.Status);
        var generalComment = Assert.Single(general.Comments);
        Assert.Equal("201", generalComment.CommentId);
        Assert.Equal("Erin Example", generalComment.AuthorDisplayName);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 8, 30, 0, TimeSpan.Zero), generalComment.EditedAt);
        Assert.True(generalComment.IsAiAuthored);
        Assert.Equal(jobId, generalComment.OriginatingJobId);

        var resolved = conversation.Threads[1];
        Assert.Equal(PullRequestViewThreadKind.File, resolved.Kind);
        Assert.Null(resolved.ProviderThreadId);
        Assert.Equal("src/Parser.cs", resolved.FilePath);
        Assert.Equal(10, resolved.Line);
        Assert.Null(resolved.OldLine);
        Assert.Equal("Fixed", resolved.Status);
        Assert.Equal(["101", "103"], resolved.Comments.Select(comment => comment.CommentId));
        Assert.Equal([true, false], resolved.Comments.Select(comment => comment.IsAiAuthored));

        // Each review comment carries the review whose listing returned it, through which Forgejo deletes it.
        Assert.Equal(["1", "2"], resolved.Comments.Select(comment => comment.ReviewId));
        Assert.Null(generalComment.ReviewId);

        var summary = conversation.Threads[2];
        Assert.Equal(PullRequestViewThreadKind.ReviewSummary, summary.Kind);
        Assert.Equal("COMMENT", summary.ReviewState);
        Assert.Null(summary.Status);
        var summaryComment = Assert.Single(summary.Comments);
        Assert.Equal("1", summaryComment.CommentId);
        Assert.Equal("## Review summary", summaryComment.Body);
        Assert.True(summaryComment.IsAiAuthored);

        // A comment on the old side of the diff has no line on the new side.
        var oldSide = conversation.Threads[3];
        Assert.Equal(PullRequestViewThreadKind.File, oldSide.Kind);
        Assert.Equal("src/Old.cs", oldSide.FilePath);
        Assert.Null(oldSide.Line);
        Assert.Equal(5, oldSide.OldLine);
        Assert.Equal("Active", oldSide.Status);

        // An approval without a summary still shows the decision.
        var approval = conversation.Threads[4];
        Assert.Equal("APPROVED", approval.ReviewState);
        Assert.Equal("", Assert.Single(approval.Comments).Body);

        var dismissed = conversation.Threads[5];
        Assert.Equal("DISMISSED", dismissed.ReviewState);
        Assert.False(Assert.Single(dismissed.Comments).IsAiAuthored);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, PullRequestViewReadFailure.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    public async Task ReadConversationAsync_FailedAnswer_RaisesTheMatchingFailure(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => new HttpResponseMessage(status),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
    }

    // A listing that answers null instead of a page fails the read, so the conversation does not lose its reviews or comments
    // without a failure.
    [Theory]
    [InlineData("reviews")]
    [InlineData("comments")]
    public async Task ReadConversationAsync_NullPage_IsAFailedRead(string listing)
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => listing == "reviews" ? ForgejoTestHelpers.CreateJsonResponse<object?>(null) : Paged(0),
            Repo + "/issues/7/comments" => listing == "comments" ? ForgejoTestHelpers.CreateJsonResponse<object?>(null) : Paged(0),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, exception.Failure);
    }

    // An empty page while X-Total-Count reports more items fails the read, so the items of the earlier pages never count as
    // the complete listing.
    [Theory]
    [InlineData("reviews")]
    [InlineData("comments")]
    public async Task ReadConversationAsync_EmptyPageBeforeTheReportedTotal_IsAFailedRead(string listing)
    {
        var sut = this.CreateReader(request =>
        {
            var secondPage = request.RequestUri!.Query.Contains("page=2", StringComparison.Ordinal);
            return request.RequestUri.GetLeftPart(UriPartial.Path) switch
            {
                Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
                Pull + "/reviews" when listing == "reviews" && secondPage => Paged(3),
                Pull + "/reviews" => Paged(
                    listing == "reviews" ? 3 : 2,
                    Review(1, "alice", "First", "COMMENT", commentsCount: 0, submittedAt: "2026-11-02T09:00:00Z"),
                    Review(2, "bob", "Second", "COMMENT", commentsCount: 0, submittedAt: "2026-11-02T10:00:00Z")),
                Repo + "/issues/7/comments" when listing == "comments" && secondPage => Paged(3),
                Repo + "/issues/7/comments" => Paged(
                    listing == "comments" ? 3 : 2,
                    IssueComment(201, "2026-11-02T08:00:00Z"),
                    IssueComment(202, "2026-11-02T08:30:00Z")),
                _ => null,
            };
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, exception.Failure);
    }

    // Forgejo forms a conversation from the comments of one review on one line and records its resolution on the first
    // comment. A reply without a resolver leaves the conversation resolved, and an unresolved conversation of another review
    // on the same line keeps the thread active.
    [Fact]
    public async Task ReadConversationAsync_ThreadOfSeveralReviews_IsFixedOnlyWhenTheConversationOfEveryReviewIsResolved()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => Paged(
                2,
                Review(1, "alice", "", "COMMENT", commentsCount: 3, submittedAt: "2026-11-02T09:00:00Z"),
                Review(2, "bob", "", "COMMENT", commentsCount: 1, submittedAt: "2026-11-02T10:00:00Z")),
            Pull + "/reviews/1/comments" => ForgejoTestHelpers.CreateJsonResponse(
                new[]
                {
                    ReviewComment(101, "alice", "src/A.cs", position: 10, originalPosition: 0, createdAt: "2026-11-02T09:00:01Z", resolver: "alice"),
                    ReviewComment(102, "bob", "src/A.cs", position: 10, originalPosition: 0, createdAt: "2026-11-02T09:30:00Z"),
                    ReviewComment(103, "alice", "src/B.cs", position: 20, originalPosition: 0, createdAt: "2026-11-02T09:00:02Z", resolver: "alice"),
                }),
            Pull + "/reviews/2/comments" => ForgejoTestHelpers.CreateJsonResponse(
                new[]
                {
                    ReviewComment(104, "bob", "src/B.cs", position: 20, originalPosition: 0, createdAt: "2026-11-02T10:00:01Z"),
                }),
            Repo + "/issues/7/comments" => Paged(0),
            _ => null,
        });

        var conversation = await sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        var files = conversation.Threads.Where(thread => thread.Kind == PullRequestViewThreadKind.File).ToList();
        Assert.Equal(["file:src/A.cs:10:101", "file:src/B.cs:20:103"], files.Select(thread => thread.ThreadId));
        Assert.Equal(["101", "102"], files[0].Comments.Select(comment => comment.CommentId));
        Assert.Equal("Fixed", files[0].Status);
        Assert.Equal(["103", "104"], files[1].Comments.Select(comment => comment.CommentId));
        Assert.Equal("Active", files[1].Status);
    }

    [Fact]
    public async Task ReadConversationAsync_AnswerForAnotherRepository_IsNotFoundWithoutReadingTheConversation()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(baseRepositoryId: 99)),
            Pull + "/reviews" => Paged(0),
            Repo + "/issues/7/comments" => Paged(0),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, exception.Failure);
        Assert.DoesNotContain(this._requests, request => request.Uri.StartsWith(Pull + "/reviews", StringComparison.Ordinal));
        Assert.DoesNotContain(this._requests, request => request.Uri.StartsWith(Repo + "/issues/7/comments", StringComparison.Ordinal));
    }

    // Forgejo counts the position in the commit that added the line, here line 2 of the first commit. A later commit added a
    // line above, so the comment is on line 3. The key of the thread keeps the position.
    [Fact]
    public async Task ReadConversationAsync_ACommentOnALineThatALaterCommitMoved_HasTheLineOfTheRevision()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => Paged(1, Review(1, "alice", "", "COMMENT", commentsCount: 1, submittedAt: "2026-11-02T09:00:00Z")),
            Pull + "/reviews/1/comments" => ForgejoTestHelpers.CreateJsonResponse(
                new[]
                {
                    ReviewComment(
                        101, "alice", "src/New.cs", position: 2, originalPosition: 0, createdAt: "2026-11-02T09:00:01Z",
                        diffHunk: "@@ -0,0 +1,4 @@\n+a\n+b\n+c"),
                }),
            Repo + "/issues/7/comments" => Paged(0),
            _ => null,
        });

        var conversation = await sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        var thread = Assert.Single(conversation.Threads, candidate => candidate.Kind == PullRequestViewThreadKind.File);
        Assert.Equal(("file:src/New.cs:2:101", 3), (thread.ThreadId, thread.Line));
    }

    [Fact]
    public async Task ReadConversationAsync_CommentsOnTheOldSide_HaveNoLineAndAreGroupedByTheirOriginalPosition()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => Paged(1, Review(1, "alice", "", "COMMENT", commentsCount: 4, submittedAt: "2026-11-02T09:00:00Z")),
            Pull + "/reviews/1/comments" => ForgejoTestHelpers.CreateJsonResponse(
                new[]
                {
                    ReviewComment(101, "alice", "src/Old.cs", position: 0, originalPosition: 5, createdAt: "2026-11-02T09:00:01Z"),
                    ReviewComment(102, "bob", "src/Old.cs", position: 0, originalPosition: 5, createdAt: "2026-11-02T09:00:02Z"),
                    ReviewComment(103, "alice", "src/Old.cs", position: 0, originalPosition: 6, createdAt: "2026-11-02T09:00:03Z"),
                    ReviewComment(104, "alice", "src/Old.cs", position: 5, originalPosition: 0, createdAt: "2026-11-02T09:00:04Z"),
                }),
            Repo + "/issues/7/comments" => Paged(0),
            _ => null,
        });

        var conversation = await sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        // Comments on the same old-side position form one thread, and a new-side line with the same number is another one.
        var files = conversation.Threads.Where(thread => thread.Kind == PullRequestViewThreadKind.File).ToList();
        Assert.Equal(["file:src/Old.cs:old:5:101", "file:src/Old.cs:old:6:103", "file:src/Old.cs:5:104"], files.Select(thread => thread.ThreadId));
        Assert.Equal(["101", "102"], files[0].Comments.Select(comment => comment.CommentId));
        Assert.Equal([null, null, 5], files.Select(thread => thread.Line));
    }

    // A Git path can contain a colon. A comment on the new side at position 5 of src/a:old and a comment on the old side at
    // original position 5 of src/a are two threads, each under its own file and line.
    [Fact]
    public async Task ReadConversationAsync_PathWithAColon_KeepsTheThreadsOfBothSidesApart()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => Paged(1, Review(1, "alice", "", "COMMENT", commentsCount: 2, submittedAt: "2026-11-02T09:00:00Z")),
            Pull + "/reviews/1/comments" => ForgejoTestHelpers.CreateJsonResponse(
                new[]
                {
                    ReviewComment(101, "alice", "src/a:old", position: 5, originalPosition: 0, createdAt: "2026-11-02T09:00:01Z"),
                    ReviewComment(102, "bob", "src/a", position: 0, originalPosition: 5, createdAt: "2026-11-02T09:00:02Z"),
                }),
            Repo + "/issues/7/comments" => Paged(0),
            _ => null,
        });

        var conversation = await sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        var files = conversation.Threads.Where(thread => thread.Kind == PullRequestViewThreadKind.File).ToList();
        Assert.Equal(2, files.Count);
        Assert.Equal(["src/a:old", "src/a"], files.Select(thread => thread.FilePath));
        Assert.Equal([5, null], files.Select(thread => thread.Line));
        Assert.Equal(["101"], files[0].Comments.Select(comment => comment.CommentId));
        Assert.Equal(["102"], files[1].Comments.Select(comment => comment.CommentId));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, PullRequestViewReadFailure.Throttled)]
    [InlineData(HttpStatusCode.InternalServerError, PullRequestViewReadFailure.Failed)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    public async Task ReadConversationAsync_VerificationRequestFails_RaisesTheFailureOfTheAnswer(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        this._userResponse = () => new HttpResponseMessage(status);
        var sut = this.CreateReader(_ => null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
        Assert.Equal([ApiBase + "/user"], this._requests.Select(request => request.Uri));
    }

    // The listing gives the change type, the old path of a renamed file and the line counts, and no patch. The revision
    // compares the head with the merge base.
    [Fact]
    public async Task ReadChangesAsync_ListsTheFilesWithRenamesAndLineCounts()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/files" => Paged(4, ChangedFiles()),
            _ => null,
        });

        var changes = await sut.ReadChangesAsync(this.Target(), null, CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision("head-sha", "merge-base-sha"), changes.Revision);
        Assert.Equal(
        [
            new PullRequestViewChangedFile("src/main.go", null, ChangeType.Edit, 3, 3),
            new PullRequestViewChangedFile("src/reader.go", "src/old_reader.go", ChangeType.Rename, 2, 1),
            new PullRequestViewChangedFile("src/gone.go", null, ChangeType.Delete, 0, 4),
            new PullRequestViewChangedFile("src/copy.go", null, ChangeType.Add, 5, 0),
        ], changes.Files);
        Assert.Empty(changes.Diffs);
    }

    [Fact]
    public async Task ReadChangesAsync_PushDuringTheListing_FailsWithAMessage()
    {
        var reads = 0;
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(mergeBase: ++reads == 1 ? "merge-base-sha" : "new-merge-base-sha")),
            Pull + "/files" => Paged(4, ChangedFiles()),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadChangesAsync(this.Target(), null, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("new commits", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadChangesAsync_WithAComparison_ComparesTheReviewedHeadWithTheHead()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Repo + "/compare/head-sha..." + Reviewed => ForgejoTestHelpers.CreateJsonResponse(new { total_commits = 0, files = Array.Empty<object>() }),
            Repo + "/compare/" + Reviewed + "...head-sha" => ForgejoTestHelpers.CreateJsonResponse(
                new { total_commits = 1, commits = new[] { Commit(("src/main.go", "modified")) } }),
            _ => null,
        });

        var changes = await sut.ReadChangesAsync(this.Target(), Reviewed, CancellationToken.None);

        Assert.Equal(new PullRequestViewChangedFile("src/main.go", null, ChangeType.Edit), Assert.Single(changes.Files));
        Assert.DoesNotContain(this._requests, request => request.Uri.Contains("/files", StringComparison.Ordinal));
    }

    // Forgejo compares from the merge base. After a rebase or a force push, the reviewed head has commits that the head
    // does not contain, and the files from the merge base are not the changes since the review.
    [Fact]
    public async Task ReadChangesAsync_ReviewedHeadNoLongerInTheHistory_FailsWithAMessage()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Repo + "/compare/head-sha..." + Reviewed => ForgejoTestHelpers.CreateJsonResponse(
                new { total_commits = 1, files = ChangedFiles().Take(1).ToArray() }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadChangesAsync(this.Target(), Reviewed, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("no longer part of the history of the branch", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(this._requests, request => request.Uri.EndsWith(Reviewed + "...head-sha", StringComparison.Ordinal));
    }

    // The diff of a renamed file compares the old path at the base with the new path at the head, and the diff headers
    // name both paths.
    [Fact]
    public async Task ReadFileDiffAsync_RenamedFile_ComparesTheOldPathAtTheBaseWithTheNewPathAtTheHead()
    {
        var sut = this.CreateReader(request => request.RequestUri!.PathAndQuery switch
        {
            "/api/v1/repos/team/repo/raw/src/old_reader.go?ref=merge-base-sha" => Text("package src\nfunc Read() {}\n"),
            "/api/v1/repos/team/repo/raw/src/reader.go?ref=head-sha" => Text("package src\nfunc Read() error {}\n"),
            _ => null,
        });

        var diff = await sut.ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-sha", "merge-base-sha"),
            new PullRequestViewChangedFile("src/reader.go", "src/old_reader.go", ChangeType.Rename), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, diff.Availability);
        Assert.StartsWith("--- a/src/old_reader.go\n+++ b/src/reader.go\n", diff.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("+func Read() error {}", diff.UnifiedDiff, StringComparison.Ordinal);
        Assert.Equal(1, diff.Additions);
        Assert.Equal(1, diff.Deletions);
    }

    // A file that was renamed without a change of its content has a diff with both paths in the headers and no hunk.
    [Fact]
    public async Task ReadFileDiffAsync_RenamedFileWithEqualContent_ReturnsTheHeadersWithoutHunks()
    {
        var sut = this.CreateReader(request => request.RequestUri!.PathAndQuery switch
        {
            "/api/v1/repos/team/repo/raw/src/old_reader.go?ref=merge-base-sha" => Text("package src\n"),
            "/api/v1/repos/team/repo/raw/src/reader.go?ref=head-sha" => Text("package src\n"),
            _ => null,
        });

        var diff = await sut.ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-sha", "merge-base-sha"),
            new PullRequestViewChangedFile("src/reader.go", "src/old_reader.go", ChangeType.Rename), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, diff.Availability);
        Assert.Equal("--- a/src/old_reader.go\n+++ b/src/reader.go\n", diff.UnifiedDiff);
        Assert.Equal(0, diff.Additions);
        Assert.Equal(0, diff.Deletions);
    }

    // Forgejo lists the files of a comparison commit by commit, newest first. The file list holds each file once, with the
    // change from the reviewed head to the head: a file that two commits changed is modified, a file that one commit added
    // and a later one removed is left out, and a rename is a deletion and an addition.
    [Fact]
    public async Task ReadChangesAsync_WithAComparison_CombinesTheFilesOfTheCommits()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Repo + "/compare/head-sha..." + Reviewed => ForgejoTestHelpers.CreateJsonResponse(new { total_commits = 0, files = Array.Empty<object>() }),
            Repo + "/compare/" + Reviewed + "...head-sha" => ForgejoTestHelpers.CreateJsonResponse(
                new
                {
                    total_commits = 3,
                    commits = new[]
                    {
                        Commit(("src/main.go", "modified"), ("src/scratch.go", "removed")),
                        Commit(("src/main.go", "modified"), ("src/new.go", "added"), ("src/legacy.go", "removed")),
                        Commit(("src/scratch.go", "added"), ("src/reader.go", "added"), ("src/old_reader.go", "removed")),
                    },
                }),
            _ => null,
        });

        var changes = await sut.ReadChangesAsync(this.Target(), Reviewed, CancellationToken.None);

        Assert.Equal(
        [
            new PullRequestViewChangedFile("src/legacy.go", null, ChangeType.Delete),
            new PullRequestViewChangedFile("src/main.go", null, ChangeType.Edit),
            new PullRequestViewChangedFile("src/new.go", null, ChangeType.Add),
            new PullRequestViewChangedFile("src/old_reader.go", null, ChangeType.Delete),
            new PullRequestViewChangedFile("src/reader.go", null, ChangeType.Add),
        ], changes.Files);
    }

    // A file above the size limit of a diff is not read as a whole, and its diff is unavailable with the reason.
    [Fact]
    public async Task ReadFileDiffAsync_FileAboveTheSizeLimit_IsUnavailableAsTooLarge()
    {
        var large = new string('x', PullRequestViewFileContent.MaxBytes + 1);
        var sut = this.CreateReader(request => request.RequestUri!.PathAndQuery switch
        {
            "/api/v1/repos/team/repo/raw/data/export.csv?ref=merge-base-sha" => Text("a\n"),
            "/api/v1/repos/team/repo/raw/data/export.csv?ref=head-sha" => Text(large),
            _ => null,
        });

        var diff = await sut.ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-sha", "merge-base-sha"),
            new PullRequestViewChangedFile("data/export.csv", null, ChangeType.Edit), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.ProviderUnavailable, diff.Availability);
        Assert.Null(diff.UnifiedDiff);
        Assert.Equal("The file is larger than 2 MiB, so ProPR shows no diff of it.", diff.Message);
    }

    // Git treats content with a NUL byte in its first 8,000 bytes as binary, whatever the name of the file.
    [Fact]
    public async Task ReadFileDiffAsync_ContentWithANulByte_IsBinary()
    {
        var sut = this.CreateReader(request => request.RequestUri!.PathAndQuery switch
        {
            "/api/v1/repos/team/repo/raw/build/module.wasm?ref=merge-base-sha" => Text("\0asm\u0001\0\0\0"),
            "/api/v1/repos/team/repo/raw/build/module.wasm?ref=head-sha" => Text("\0asm\u0001\0\0\0\u0001"),
            _ => null,
        });

        var diff = await sut.ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-sha", "merge-base-sha"),
            new PullRequestViewChangedFile("build/module.wasm", null, ChangeType.Edit), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Binary, diff.Availability);
        Assert.Null(diff.UnifiedDiff);
    }

    // The diff builder ignores one final line terminator, so the change of the final line terminator alone is shown as a
    // changed last line with Git's marker line.
    [Fact]
    public async Task ReadFileDiffAsync_RemovedFinalNewline_ShowsTheChangedLastLineWithTheMarker()
    {
        var sut = this.CreateReader(request => request.RequestUri!.PathAndQuery switch
        {
            "/api/v1/repos/team/repo/raw/README.md?ref=merge-base-sha" => Text("# Shop\nhello\n"),
            "/api/v1/repos/team/repo/raw/README.md?ref=head-sha" => Text("# Shop\nhello"),
            _ => null,
        });

        var diff = await sut.ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-sha", "merge-base-sha"),
            new PullRequestViewChangedFile("README.md", null, ChangeType.Edit), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, diff.Availability);
        Assert.EndsWith("-hello\n+hello\n\\ No newline at end of file", diff.UnifiedDiff!.TrimEnd('\n'), StringComparison.Ordinal);
        Assert.Equal(1, diff.Additions);
        Assert.Equal(1, diff.Deletions);
    }

    // A comparison takes the reviewed head as the base side. An added file has no base side, and a binary file is
    // answered without a read.
    [Fact]
    public async Task ReadFileDiffAsync_ReadsTheReviewedHeadForAComparison_AndNoBaseForAnAddedOrBinaryFile()
    {
        var sut = this.CreateReader(request => request.RequestUri!.PathAndQuery switch
        {
            "/api/v1/repos/team/repo/raw/src/main.go?ref=" + Reviewed => Text("a\n"),
            "/api/v1/repos/team/repo/raw/src/main.go?ref=head-sha" => Text("b\n"),
            "/api/v1/repos/team/repo/raw/src/new.go?ref=head-sha" => Text("c\n"),
            _ => null,
        });
        var revision = new PullRequestViewRevision("head-sha", "merge-base-sha");

        var compared = await sut.ReadFileDiffAsync(
            this.Target(), revision, new PullRequestViewChangedFile("src/main.go", null, ChangeType.Edit), Reviewed, CancellationToken.None);
        var added = await sut.ReadFileDiffAsync(
            this.Target(), revision, new PullRequestViewChangedFile("src/new.go", null, ChangeType.Add), null, CancellationToken.None);
        var binary = await sut.ReadFileDiffAsync(
            this.Target(), revision, new PullRequestViewChangedFile("docs/logo.png", null, ChangeType.Add), null, CancellationToken.None);

        Assert.Contains("-a", compared.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("+c", added.UnifiedDiff, StringComparison.Ordinal);
        Assert.Equal(FileDiffAvailability.Binary, binary.Availability);
        Assert.DoesNotContain(this._requests, request => request.Uri.Contains("ref=merge-base-sha", StringComparison.Ordinal));
        Assert.DoesNotContain(this._requests, request => request.Uri.Contains("logo.png", StringComparison.Ordinal));
    }

    private static object[] ChangedFiles() =>
    [
        new { filename = "src/main.go", status = "changed", additions = 3, deletions = 3 },
        new { filename = "src/reader.go", previous_filename = "src/old_reader.go", status = "renamed", additions = 2, deletions = 1 },
        new { filename = "src/gone.go", status = "deleted", additions = 0, deletions = 4 },
        new { filename = "src/copy.go", previous_filename = "src/main.go", status = "copied", additions = 5, deletions = 0 },
    ];

    private static object Commit(params (string Path, string Status)[] files) =>
        new { files = files.Select(file => new { filename = file.Path, status = file.Status }).ToArray() };

    private static HttpResponseMessage Text(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };

    // Forgejo lists the commits of a pull request newest first and clamps the page size, so the reader follows the total
    // in X-Total-Count. The reader asks Forgejo to leave out the files and the signature check of each commit.
    [Fact]
    public async Task ReadRevisionsAsync_ListsTheCommitsNewestFirstAcrossPages_WithoutFilesAndVerification()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri switch
        {
            Pull + "/commits?limit=100&page=1&files=false&verification=false" =>
                Paged(3, RevisionCommit("c3", "Apply the discount\n\nThe rate is 15 percent."), RevisionCommit("c2", "Add codes")),
            Pull + "/commits?limit=100&page=2&files=false&verification=false" => Paged(3, RevisionCommit("c1", "Start")),
            _ => null,
        });

        var revisions = await sut.ReadRevisionsAsync(this.Target(), CancellationToken.None);

        Assert.Equal(["c3", "c2", "c1"], revisions.Revisions.Select(revision => revision.HeadSha));
        Assert.Equal("Apply the discount", revisions.Revisions[0].Title);
        Assert.Equal("Alice", revisions.Revisions[0].Author);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), revisions.Revisions[0].CreatedAt);
        Assert.Null(revisions.Revisions[0].Iteration);
        Assert.False(revisions.Truncated);
    }

    private static object RevisionCommit(string sha, string message) =>
        new
        {
            sha,
            created = "2026-12-01T10:00:00Z",
            commit = new
            {
                message,
                author = new { name = "Alice", date = "2026-12-01T09:00:00Z" },
                committer = new { name = "Alice", date = "2026-12-01T10:00:00Z" },
            },
        };

    private ForgejoPullRequestViewReader CreateReader(Func<HttpRequestMessage, HttpResponseMessage?> responder)
    {
        var factory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
        {
            this._requests.Add(
                (request.RequestUri!.AbsoluteUri,
                    request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return this._userResponse?.Invoke() ?? ForgejoTestHelpers.CreateJsonResponse(new { login = "propr-bot" });
            }

            // The repository identifier of the target resolves to team/repo unless the test answers otherwise.
            return responder(request) ?? (request.RequestUri.AbsoluteUri == Repository
                ? ForgejoTestHelpers.CreateJsonResponse(new { id = 55, full_name = "team/repo" })
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var verifier = new ForgejoConnectionVerifier(this._connections, factory);
        return new ForgejoPullRequestViewReader(
            verifier, factory, new ForgejoLinkedItemProvider(verifier, factory, NullLogger<ForgejoLinkedItemProvider>.Instance));
    }

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.Forgejo, HostBaseUrl, HostBaseUrl, "team", "55", 7);

    private static object PullRequest(
        string title = "Change",
        string body = "",
        string? mergeBase = "merge-base-sha",
        long baseRepositoryId = 55,
        string headRef = "feature/parser") =>
        new
        {
            number = 7,
            title,
            body,
            state = "open",
            draft = false,
            merged = false,
            merged_at = (string?)null,
            html_url = HostBaseUrl + "/team/repo/pulls/7",
            user = new { login = "alice", full_name = "" },
            head = new { @ref = headRef, label = "feature/parser", sha = "head-sha", repo_id = 55 },
            @base = new { @ref = "main", sha = "base-sha", repo_id = baseRepositoryId },
            merge_base = mergeBase,
        };

    private static object Review(long id, string login, string body, string state, int commentsCount, string? submittedAt, bool dismissed = false) =>
        new
        {
            id,
            user = new { login, full_name = "" },
            body,
            state,
            dismissed,
            submitted_at = submittedAt,
            comments_count = commentsCount,
        };

    private static object ReviewComment(
        long id, string login, string path, int position, int originalPosition, string createdAt, string? resolver = null, string? diffHunk = null) =>
        new
        {
            id,
            user = new { login, full_name = "" },
            resolver = resolver is null ? null : new { login = resolver, full_name = "" },
            body = $"Comment {id}",
            path,
            position,
            original_position = originalPosition,
            diff_hunk = diffHunk,
            created_at = createdAt,
            updated_at = createdAt,
        };

    private static object IssueComment(long id, string createdAt) =>
        new
        {
            id,
            user = new { login = "erin", full_name = "" },
            body = $"Comment {id}",
            created_at = createdAt,
            updated_at = createdAt,
        };

    private static HttpResponseMessage Paged(int total, params object[] items)
    {
        var response = ForgejoTestHelpers.CreateJsonResponse(items);
        response.Headers.TryAddWithoutValidation("X-Total-Count", total.ToString(CultureInfo.InvariantCulture));
        return response;
    }
}
