// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

public sealed partial class GitHubPullRequestViewReaderTests
{
    private const string PullRequestPath = "/repos/acme/shop/pulls/7";
    private const string IssueCommentsPath = "/repos/acme/shop/issues/7/comments?per_page=100&page=1";
    private const string ReviewsPath = "/repos/acme/shop/pulls/7/reviews?per_page=100&page=1";
    private const string FilesPath = "/repos/acme/shop/pulls/7/files?per_page=100&page=1";
    private const string TotalsBlob = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string SumsBlob = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string Reviewed = "1111111111111111111111111111111111111111";

    private static readonly DateTimeOffset Created = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReadOverviewAsync_MapsDescriptionBranchesRevisionAndClosingIssuesWithState()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest(draft: true)));
        fixture.RouteGraphQl(
            "closingIssuesReferences",
            _ => ClosingIssues(
                false,
                null,
                new { number = 3, title = "Totals are wrong", state = "OPEN", url = "https://github.com/acme/shop/issues/3" },
                new { number = 4, title = "Old report", state = "CLOSED", url = "https://github.com/acme/shop/issues/4" }));

        var overview = await fixture.Reader.ReadOverviewAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal("Fix totals", overview.Title);
        Assert.Equal("Closes #3. ![chart](https://github.com/user-attachments/assets/chart)", overview.Description);
        Assert.Equal(CodeReviewState.Draft, overview.State);
        Assert.Equal(new PullRequestIndexPerson("octo-author", "octo-author"), overview.Author);
        Assert.Equal("feature/totals", overview.SourceBranch);
        Assert.Equal("main", overview.TargetBranch);
        Assert.Equal("https://github.com/acme/shop/pull/7", overview.WebUrl);
        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), overview.Revision);
        Assert.Equal(
        [
            new PullRequestViewLinkedItem("3", "Issue", "Totals are wrong", "open", "https://github.com/acme/shop/issues/3"),
            new PullRequestViewLinkedItem("4", "Issue", "Old report", "closed", "https://github.com/acme/shop/issues/4"),
        ], overview.LinkedItems);
        var linkedQuery = Assert.Single(fixture.GraphQlBodies);
        Assert.Equal("acme", linkedQuery.GetProperty("variables").GetProperty("owner").GetString());
        Assert.Equal("shop", linkedQuery.GetProperty("variables").GetProperty("name").GetString());
        Assert.Equal(7, linkedQuery.GetProperty("variables").GetProperty("number").GetInt32());
    }

    // A pull request that closes more issues than one page holds lists all of them, read page by page with the cursor.
    [Fact]
    public async Task ReadOverviewAsync_ReadsEveryPageOfTheClosingIssues()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        object Issue(int number) => new { number, title = $"Issue {number}", state = "OPEN", url = $"https://github.com/acme/shop/issues/{number}" };
        fixture.RouteGraphQl(
            "closingIssuesReferences",
            body => body.GetProperty("variables").GetProperty("after").ValueKind == JsonValueKind.Null
                ? ClosingIssues(true, "issues-1", Enumerable.Range(1, 21).Select(Issue).ToArray())
                : ClosingIssues(false, null, Enumerable.Range(22, 3).Select(Issue).ToArray()));

        var overview = await fixture.Reader.ReadOverviewAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(Enumerable.Range(1, 24).Select(number => number.ToString(CultureInfo.InvariantCulture)), overview.LinkedItems.Select(item => item.Key));
        Assert.Equal(2, fixture.GraphQlBodies.Count);
        Assert.Equal("issues-1", fixture.GraphQlBodies[1].GetProperty("variables").GetProperty("after").GetString());
    }

    [Fact]
    public async Task ReadOverviewAsync_ClosingIssueReadFails_ReturnsOverviewWithoutLinkedItems()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        fixture.RouteGraphQl("closingIssuesReferences", _ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        var overview = await fixture.Reader.ReadOverviewAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Open, overview.State);
        Assert.Empty(overview.LinkedItems);
    }

    [Fact]
    public async Task ReadConversationAsync_CombinesReviewThreadsIssueCommentsAndReviewSummaries()
    {
        var fixture = new Fixture();
        fixture.RouteGraphQl(
            "reviewThreads",
            _ => ReviewThreads(
                false,
                null,
                new
                {
                    id = "PRRT_file",
                    isResolved = false,
                    path = "src/Totals.cs",
                    line = 18,
                    startLine = 16,
                    diffSide = "RIGHT",
                    startDiffSide = "RIGHT",
                    comments = Comments(
                        ReviewComment(101, "reviewer", "User", "Round here.", Created.AddMinutes(2), Created.AddMinutes(4)),
                        ReviewComment(102, "octo-author", "User", "Done.", Created.AddMinutes(5))),
                },
                new
                {
                    id = "PRRT_resolved",
                    isResolved = true,
                    path = "src/Old.cs",
                    line = 7,
                    startLine = 5,
                    diffSide = "LEFT",
                    startDiffSide = "LEFT",
                    comments = Comments(ReviewComment(103, "reviewer", "User", "Removed line.", Created.AddMinutes(6))),
                }));
        fixture.Route(
            IssueCommentsPath,
            () => Json(
                new object[]
                {
                    new
                    {
                        id = 201, body = "Thanks for the change.", user = new { login = "reviewer" }, created_at = Created.AddMinutes(1),
                        updated_at = Created.AddMinutes(1),
                    },
                    new
                    {
                        id = 202, body = "Edited later.", user = new { login = "octo-author" }, created_at = Created.AddMinutes(7),
                        updated_at = Created.AddMinutes(9),
                    },
                }));
        fixture.Route(
            ReviewsPath,
            () => Json(
                new object[]
                {
                    Review(301, "reviewer", "Please round the totals.", "CHANGES_REQUESTED", Created.AddMinutes(3)),
                    Review(302, "reviewer", "", "COMMENTED", Created.AddMinutes(4)),
                    Review(303, "lead", "", "APPROVED", Created.AddMinutes(8)),
                    Review(304, "lead", "Draft notes.", "PENDING", null),
                }));

        var conversation = await fixture.Reader.ReadConversationAsync(fixture.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        Assert.Equal(
            ["comment-201", "PRRT_file", "review-301", "PRRT_resolved", "comment-202", "review-303"],
            conversation.Threads.Select(thread => thread.ThreadId));

        var general = conversation.Threads[0];
        Assert.Equal(PullRequestViewThreadKind.General, general.Kind);
        Assert.Null(general.ProviderThreadId);
        Assert.Null(general.Status);
        var generalComment = Assert.Single(general.Comments);
        Assert.Equal("201", generalComment.CommentId);
        Assert.Equal("reviewer", generalComment.AuthorLogin);
        Assert.Equal("reviewer", generalComment.AuthorDisplayName);
        Assert.Null(generalComment.EditedAt);

        var file = conversation.Threads[1];
        Assert.Equal(PullRequestViewThreadKind.File, file.Kind);
        Assert.Equal("PRRT_file", file.ProviderThreadId);
        Assert.Equal("src/Totals.cs", file.FilePath);
        // A range gives its last line in Line and its first line in StartLine.
        Assert.Equal((18, null, 16), (file.Line, file.OldLine, file.StartLine));
        Assert.Equal("Active", file.Status);
        Assert.Equal(Created.AddMinutes(5), file.UpdatedAt);
        Assert.Equal(["101", "102"], file.Comments.Select(comment => comment.CommentId));
        Assert.Equal(Created.AddMinutes(2), file.Comments[0].PublishedAt);
        Assert.Equal(Created.AddMinutes(4), file.Comments[0].EditedAt);
        Assert.Equal("Round here.", file.Comments[0].Body);

        var summary = conversation.Threads[2];
        Assert.Equal(PullRequestViewThreadKind.ReviewSummary, summary.Kind);
        Assert.Null(summary.ProviderThreadId);
        Assert.Equal("301", Assert.Single(summary.Comments).CommentId);
        Assert.Equal("CHANGES_REQUESTED", summary.ReviewState);
        Assert.Equal("Please round the totals.", summary.Comments[0].Body);

        var resolved = conversation.Threads[3];
        Assert.Equal("Fixed", resolved.Status);

        // A range on the old side has no line on the new side.
        Assert.Equal((null, 7, 5), (resolved.Line, resolved.OldLine, resolved.StartLine));

        Assert.Equal(Created.AddMinutes(9), conversation.Threads[4].Comments[0].EditedAt);

        var approval = conversation.Threads[5];
        Assert.Equal("APPROVED", approval.ReviewState);
        Assert.Equal(string.Empty, Assert.Single(approval.Comments).Body);
        Assert.All(conversation.Threads.SelectMany(thread => thread.Comments), comment => Assert.False(comment.IsSystem));
    }

    [Fact]
    public async Task ReadConversationAsync_ReadsEveryPageOfReviewThreads()
    {
        var fixture = new Fixture();
        fixture.RouteGraphQl(
            "reviewThreads",
            body => body.GetProperty("variables").GetProperty("after").ValueKind == JsonValueKind.Null
                ? ReviewThreads(true, "cursor-1", Thread("PRRT_1", ReviewComment(1, "reviewer", "User", "First.", Created)))
                : ReviewThreads(false, null, Thread("PRRT_2", ReviewComment(2, "reviewer", "User", "Second.", Created.AddMinutes(1)))));
        fixture.RouteEmptyConversation();

        var conversation = await fixture.Reader.ReadConversationAsync(fixture.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        Assert.Equal(["PRRT_1", "PRRT_2"], conversation.Threads.Select(thread => thread.ThreadId));
        Assert.Equal("cursor-1", fixture.GraphQlBodies[1].GetProperty("variables").GetProperty("after").GetString());
    }

    [Fact]
    public async Task ReadConversationAsync_MarksProPrCommentsThroughLoginAndProvenance()
    {
        var job = Guid.NewGuid();
        var fixture = new Fixture();
        fixture.RouteGraphQl(
            "reviewThreads",
            _ => ReviewThreads(
                false,
                null,
                Thread(
                    "PRRT_finding",
                    ReviewComment(101, "meister-dev", "User", "Finding.", Created),
                    ReviewComment(102, "reviewer", "User", "Disagree.", Created.AddMinutes(1))),
                Thread("PRRT_app", ReviewComment(103, "propr-app", "Bot", "App finding.", Created.AddMinutes(2)))));
        fixture.Route(
            IssueCommentsPath,
            () => Json(
                new object[]
                {
                    new
                    {
                        id = 201, body = "Summary.", user = new { login = "reviewer" }, created_at = Created.AddMinutes(3), updated_at = Created.AddMinutes(3)
                    },
                    new
                    {
                        id = 202, body = "Question.", user = new { login = "reviewer" }, created_at = Created.AddMinutes(4), updated_at = Created.AddMinutes(4)
                    },
                }));
        fixture.Route(
            ReviewsPath,
            () => Json(
                new[]
                {
                    Review(301, "meister-dev", "Review body.", "COMMENTED", Created.AddMinutes(5)),
                    Review(302, "reviewer", "Human review.", "APPROVED", Created.AddMinutes(6)),
                }));

        // ProPR posted the issue comment 201 as an answer to the issue comment 150. The review 302 shares its number with a
        // review comment ProPR posted. Reviews and comments are counted apart.
        var ownership = ThreadOwnershipResolver.Create(
            [new PostedCommentOriginRow("150", "201", job), new PostedCommentOriginRow(null, "302", Guid.NewGuid())],
            ThreadOwnerIdentity.None,
            ProviderCommentIdScope.PullRequest);

        var conversation = await fixture.Reader.ReadConversationAsync(fixture.Target(), ownership, CancellationToken.None);

        Assert.Equal("meister-dev", ownership.Identity.Login);
        var finding = conversation.Threads.Single(thread => thread.ThreadId == "PRRT_finding").Comments;
        Assert.True(finding[0].IsAiAuthored);
        Assert.False(finding[1].IsAiAuthored);
        var app = Assert.Single(conversation.Threads.Single(thread => thread.ThreadId == "PRRT_app").Comments);
        Assert.Equal("propr-app[bot]", app.AuthorLogin);
        Assert.False(app.IsAiAuthored);
        var summary = Assert.Single(conversation.Threads.Single(thread => thread.ThreadId == "comment-201").Comments);
        Assert.True(summary.IsAiAuthored);
        Assert.Equal(job, summary.OriginatingJobId);
        Assert.False(Assert.Single(conversation.Threads.Single(thread => thread.ThreadId == "comment-202").Comments).IsAiAuthored);
        Assert.True(Assert.Single(conversation.Threads.Single(thread => thread.ThreadId == "review-301").Comments).IsAiAuthored);
        var human = Assert.Single(conversation.Threads.Single(thread => thread.ThreadId == "review-302").Comments);
        Assert.False(human.IsAiAuthored);
        Assert.Null(human.OriginatingJobId);
    }

    [Fact]
    public async Task ReadConversationAsync_IssueAndReviewCommentsWithEqualIds_MatchOnlyTheProvenanceOfTheirOwnCollection()
    {
        var reviewJob = Guid.NewGuid();
        var unresolvedJob = Guid.NewGuid();
        var replyJob = Guid.NewGuid();
        var fixture = new Fixture();
        fixture.RouteGraphQl(
            "reviewThreads",
            _ => ReviewThreads(
                false,
                null,
                Thread("PRRT_finding", ReviewComment(500, "propr-app", "Bot", "Finding.", Created)),
                Thread("PRRT_unresolved", ReviewComment(700, "propr-app", "Bot", "Finding without a recorded thread.", Created.AddMinutes(1))),
                Thread("PRRT_human", ReviewComment(600, "reviewer", "User", "Human finding.", Created.AddMinutes(2)))));
        fixture.Route(
            IssueCommentsPath,
            () => Json(
                new object[]
                {
                    new
                    {
                        id = 500, body = "Question.", user = new { login = "reviewer" }, created_at = Created.AddMinutes(3), updated_at = Created.AddMinutes(3)
                    },
                    new
                    {
                        id = 700, body = "Remark.", user = new { login = "reviewer" }, created_at = Created.AddMinutes(4), updated_at = Created.AddMinutes(4)
                    },
                    new
                    {
                        id = 600, body = "Answer.", user = new { login = "propr-app[bot]" }, created_at = Created.AddMinutes(5),
                        updated_at = Created.AddMinutes(5)
                    },
                }));
        fixture.Route(ReviewsPath, () => Json(Array.Empty<object>()));

        // ProPR records a review comment with the node id of its review thread or without a thread, and an answer in the
        // conversation with the numeric id of the issue comment it answers.
        var ownership = ThreadOwnershipResolver.Create(
            [
                new PostedCommentOriginRow("PRRT_finding", "500", reviewJob),
                new PostedCommentOriginRow(null, "700", unresolvedJob),
                new PostedCommentOriginRow("450", "600", replyJob),
            ],
            ThreadOwnerIdentity.None,
            ProviderCommentIdScope.PullRequest);

        var conversation = await fixture.Reader.ReadConversationAsync(fixture.Target(), ownership, CancellationToken.None);

        AssertPostedBy("PRRT_finding", reviewJob);
        AssertPostedBy("PRRT_unresolved", unresolvedJob);
        AssertPostedBy("PRRT_human", null);
        AssertPostedBy("comment-500", null);
        AssertPostedBy("comment-700", null);
        AssertPostedBy("comment-600", replyJob);

        void AssertPostedBy(string threadId, Guid? job)
        {
            var comment = Assert.Single(conversation.Threads.Single(thread => thread.ThreadId == threadId).Comments);
            Assert.Equal(job is not null, comment.IsAiAuthored);
            Assert.Equal(job, comment.OriginatingJobId);
        }
    }

    [Fact]
    public async Task ReadConversationAsync_ReviewThreadWithMoreThanOnePageOfComments_ReadsEveryPageByTheThreadNode()
    {
        var fixture = new Fixture();
        var firstPage = Enumerable.Range(1, 100).Select(index => ReviewComment(index, "reviewer", "User", $"Comment {index}.", Created.AddSeconds(index)))
            .ToArray();
        fixture.RouteGraphQl(
            "reviewThreads",
            _ => ReviewThreads(
                false,
                null,
                new
                {
                    id = "PRRT_long",
                    isResolved = false,
                    path = "src/Totals.cs",
                    line = 4,
                    startLine = (int?)null,
                    diffSide = "RIGHT",
                    startDiffSide = (string?)null,
                    comments = new { pageInfo = new { hasNextPage = true, endCursor = "comments-1" }, nodes = firstPage },
                },
                Thread("PRRT_short", ReviewComment(900, "reviewer", "User", "Short.", Created.AddMinutes(30)))));
        fixture.RouteGraphQl(
            "ViewReviewThreadComments",
            body => body.GetProperty("variables").GetProperty("after").GetString() == "comments-1"
                ? ThreadComments(true, "comments-2", ReviewComment(101, "reviewer", "User", "Comment 101.", Created.AddMinutes(20)))
                : ThreadComments(false, null, ReviewComment(102, "octo-author", "User", "Comment 102.", Created.AddMinutes(21))));
        fixture.RouteEmptyConversation();

        var conversation = await fixture.Reader.ReadConversationAsync(fixture.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        var thread = conversation.Threads.Single(candidate => candidate.ThreadId == "PRRT_long");
        Assert.Equal(102, thread.Comments.Count);
        Assert.Equal(
            Enumerable.Range(1, 102).Select(index => index.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            thread.Comments.Select(comment => comment.CommentId));
        Assert.Equal(Created.AddMinutes(21), thread.UpdatedAt);
        Assert.Single(conversation.Threads.Single(candidate => candidate.ThreadId == "PRRT_short").Comments);

        // Only the thread with a further page is read by its node, once per further page.
        var nodeReads = fixture.GraphQlBodies
            .Where(body => body.GetProperty("query").GetString()!.Contains("ViewReviewThreadComments", StringComparison.Ordinal))
            .Select(body => (body.GetProperty("variables").GetProperty("id").GetString(), body.GetProperty("variables").GetProperty("after").GetString()))
            .ToList();
        Assert.Equal([("PRRT_long", "comments-1"), ("PRRT_long", "comments-2")], nodeReads);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, PullRequestViewReadFailure.Throttled)]
    [InlineData(HttpStatusCode.InternalServerError, PullRequestViewReadFailure.Failed)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    public async Task ReadOverviewAsync_VerificationRequestFails_RaisesTheFailureOfTheAnswer(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        var fixture = new Fixture();
        fixture.Route("/user", () => new HttpResponseMessage(status));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadOverviewAsync(fixture.Target(), CancellationToken.None));

        Assert.Equal(expected, failure.Failure);
        Assert.Equal(["https://api.github.com/user"], fixture.Requests.Select(request => request.Uri));
    }

    [Fact]
    public async Task ReadConversationAsync_NumericRepositoryId_ResolvesOwnerAndNameThroughGitHub()
    {
        var fixture = new Fixture();
        fixture.Route("/repositories/101", () => Json(new { full_name = "acme/shop" }));
        fixture.RouteGraphQl("reviewThreads", _ => ReviewThreads(false, null));
        fixture.RouteEmptyConversation();

        var conversation = await fixture.Reader.ReadConversationAsync(fixture.Target("101"), ThreadOwnershipResolver.None, CancellationToken.None);

        Assert.Empty(conversation.Threads);
        Assert.Contains(fixture.Requests, request => request.Uri == "https://api.github.com/repositories/101");
    }

    // A target that gives the repository by its numeric id resolves the name through GitHub. A rename can give that name
    // to another repository before the conversation read, and the review threads then carry the id of the other
    // repository, so the read fails as not found and returns none of its comments.
    [Fact]
    public async Task ReadConversationAsync_NumericRepositoryId_RefusesTheConversationOfAnotherRepository()
    {
        var fixture = new Fixture();
        fixture.Route("/repositories/101", () => Json(new { full_name = "acme/shop" }));
        fixture.RouteGraphQl("reviewThreads", _ => ReviewThreadsOfRepository(202));
        fixture.RouteEmptyConversation();

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            fixture.Reader.ReadConversationAsync(fixture.Target("101"), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    [Fact]
    public async Task ReadConversationAsync_NumericRepositoryId_ReadsTheConversationOfTheSameRepository()
    {
        var fixture = new Fixture();
        fixture.Route("/repositories/101", () => Json(new { full_name = "acme/shop" }));
        fixture.RouteGraphQl("reviewThreads", _ => ReviewThreadsOfRepository(101));
        fixture.RouteEmptyConversation();

        var conversation = await fixture.Reader.ReadConversationAsync(fixture.Target("101"), ThreadOwnershipResolver.None, CancellationToken.None);

        Assert.Empty(conversation.Threads);
    }

    // The overview checks the base repository of the pull request in the same way.
    [Fact]
    public async Task ReadOverviewAsync_NumericRepositoryId_RefusesThePullRequestOfAnotherRepository()
    {
        var fixture = new Fixture();
        fixture.Route("/repositories/101", () => Json(new { full_name = "acme/shop" }));
        fixture.Route(
            PullRequestPath, () => Json(
                new
                {
                    number = 7,
                    title = "Fix totals",
                    state = "open",
                    head = new { @ref = "feature/totals", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha", repo = new { id = 202 } },
                }));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            fixture.Reader.ReadOverviewAsync(fixture.Target("101"), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    // The closing issues are read by owner and name as well, so every page carries the id of its repository. A page for
    // another repository fails the read of the closing issues, and the overview shows none of them, also not those of
    // the earlier page.
    [Fact]
    public async Task ReadOverviewAsync_NumericRepositoryId_ShowsNoClosingIssueOfAnotherRepository()
    {
        var fixture = new Fixture();
        fixture.Route("/repositories/101", () => Json(new { full_name = "acme/shop" }));
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        object Issue(int number) => new { number, title = $"Issue {number}", state = "OPEN", url = $"https://github.com/acme/shop/issues/{number}" };
        fixture.RouteGraphQl(
            "closingIssuesReferences",
            body => body.GetProperty("variables").GetProperty("after").ValueKind == JsonValueKind.Null
                ? ClosingIssuesOfRepository(101, true, "issues-1", Issue(1))
                : ClosingIssuesOfRepository(202, false, null, Issue(2)));

        var overview = await fixture.Reader.ReadOverviewAsync(fixture.Target("101"), CancellationToken.None);

        Assert.Equal(2, fixture.GraphQlBodies.Count);
        Assert.Contains("databaseId", fixture.GraphQlBodies[0].GetProperty("query").GetString(), StringComparison.Ordinal);
        Assert.Empty(overview.LinkedItems);
    }

    [Fact]
    public async Task ReadOverviewAsync_NumericRepositoryId_ShowsTheClosingIssuesOfTheSameRepository()
    {
        var fixture = new Fixture();
        fixture.Route("/repositories/101", () => Json(new { full_name = "acme/shop" }));
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        fixture.RouteGraphQl(
            "closingIssuesReferences",
            _ => ClosingIssuesOfRepository(
                101, false, null, new { number = 1, title = "Issue 1", state = "OPEN", url = "https://github.com/acme/shop/issues/1" }));

        var overview = await fixture.Reader.ReadOverviewAsync(fixture.Target("101"), CancellationToken.None);

        Assert.Equal(["1"], overview.LinkedItems.Select(item => item.Key));
    }

    [Fact]
    public async Task ReadOverviewAsync_GitHubDoesNotKnowThePullRequest_ThrowsNotFound()
    {
        var fixture = new Fixture();
        fixture.Route(
            PullRequestPath, () => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"message\":\"provider text\"}") });

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadOverviewAsync(fixture.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
        Assert.DoesNotContain("provider text", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadConversationAsync_GraphQlReportsAMissingPullRequest_ThrowsNotFound()
    {
        var fixture = new Fixture();
        fixture.RouteGraphQl(
            "reviewThreads",
            _ => Json(
                new
                {
                    data = new { repository = new { pullRequest = (object?)null } }, errors = new[] { new { type = "NOT_FOUND", message = "provider text" } }
                }));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            fixture.Reader.ReadConversationAsync(fixture.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    [Fact]
    public async Task ReadConversationAsync_GitHubRefusesTheToken_ThrowsRefused()
    {
        var fixture = new Fixture();
        fixture.RouteEmptyConversation();
        fixture.RouteGraphQl("reviewThreads", _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            fixture.Reader.ReadConversationAsync(fixture.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, failure.Failure);
    }

    // The listing gives the change type, the old path of a renamed file, the line counts and the patch of each file. The
    // diff carries file headers with the old path, and GitHub leaves out the patch of a binary file and of a very large diff.
    // The diff version of a file is its Git object at the head and a SHA-256 of its patch; without a patch it has none.
    [Fact]
    public async Task ReadChangesAsync_MapsRenamesLineCountsAndPatchesOfTheListing()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        fixture.Route(FilesPath, () => Json(ChangedFiles()));

        var changes = await fixture.Reader.ReadChangesAsync(fixture.Target(), null, CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), changes.Revision);
        Assert.Equal(
        [
            new PullRequestViewChangedFile("src/Totals.cs", null, ChangeType.Edit, 1, 1, $"{TotalsBlob}:{Sha256("@@ -1 +1 @@\n-old\n+new")}"),
            new PullRequestViewChangedFile("src/Sums.cs", "src/Totals/Sum.cs", ChangeType.Rename, 1, 0, $"{SumsBlob}:{Sha256("@@ -3,0 +4 @@\n+added")}"),
            new PullRequestViewChangedFile("src/Legacy.cs", null, ChangeType.Delete, 0, 2, Sha256("@@ -1,2 +0,0 @@\n-a\n-b")),
            new PullRequestViewChangedFile("docs/logo.png", null, ChangeType.Add, 0, 0),
            new PullRequestViewChangedFile("data/huge.json", null, ChangeType.Edit, 90000, 0),
        ], changes.Files);
        var renamed = changes.Diffs[1];
        Assert.Equal(FileDiffAvailability.Available, renamed.Availability);
        Assert.Equal("--- a/src/Totals/Sum.cs\n+++ b/src/Sums.cs\n@@ -3,0 +4 @@\n+added", renamed.UnifiedDiff);
        Assert.Equal(FileDiffAvailability.Binary, changes.Diffs[3].Availability);
        Assert.Equal(FileDiffAvailability.ProviderUnavailable, changes.Diffs[4].Availability);
        Assert.Contains("very large diffs", changes.Diffs[4].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadChangesAsync_PushDuringTheListing_FailsWithAMessage()
    {
        var fixture = new Fixture();
        var reads = 0;
        fixture.Route(PullRequestPath, () => Json(PullRequest(head: ++reads == 1 ? "head-sha" : "pushed-sha")));
        fixture.Route(FilesPath, () => Json(ChangedFiles()));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadChangesAsync(
            fixture.Target(), null, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("new commits", failure.Message, StringComparison.Ordinal);
    }

    // GitHub lists at most 3,000 files of a pull request and stops without a sign that files are missing. The number of
    // changed files of the pull request shows the difference.
    [Fact]
    public async Task ReadChangesAsync_ListingShorterThanTheChangedFilesOfThePullRequest_FailsWithAMessage()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest(changedFiles: 3200)));
        fixture.Route(FilesPath, () => Json(ChangedFiles()));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadChangesAsync(
            fixture.Target(), null, CancellationToken.None));

        Assert.Equal("GitHub listed 5 of the 3200 changed files of the pull request. GitHub lists at most 3,000 files.", failure.Message);
    }

    [Fact]
    public async Task ReadChangesAsync_WithAComparison_ListsTheFilesBetweenTheReviewedHeadAndTheHead()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        fixture.Route($"/repos/acme/shop/compare/{Reviewed}...head-sha", () => Json(new { status = "ahead", files = ChangedFiles().Take(1).ToArray() }));

        var changes = await fixture.Reader.ReadChangesAsync(fixture.Target(), Reviewed, CancellationToken.None);

        Assert.Equal("src/Totals.cs", Assert.Single(changes.Files).Path);
        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), changes.Revision);
        Assert.DoesNotContain(fixture.Requests, request => request.Uri.Contains("/files", StringComparison.Ordinal));
    }

    // GitHub compares from the merge base. After a rebase or a force push the reviewed head is no ancestor of the head, the
    // status of the comparison is diverged or behind, and the files from the merge base are not the changes since the review.
    [Theory]
    [InlineData("diverged")]
    [InlineData("behind")]
    public async Task ReadChangesAsync_ReviewedHeadNoLongerInTheHistory_FailsWithAMessage(string status)
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        fixture.Route($"/repos/acme/shop/compare/{Reviewed}...head-sha", () => Json(new { status, files = ChangedFiles().Take(1).ToArray() }));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadChangesAsync(
            fixture.Target(), Reviewed, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("no longer part of the history of the branch", failure.Message, StringComparison.Ordinal);
    }

    // An added or a removed file without a patch and without changed lines is empty, such as an __init__.py or a .gitkeep,
    // and its diff has the file headers and no hunk.
    [Fact]
    public async Task ReadChangesAsync_AddedOrRemovedEmptyFile_HasTheHeadersWithoutHunks()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        fixture.Route(
            FilesPath, () => Json(
                new object[]
                {
                    new { filename = "app/__init__.py", status = "added", additions = 0, deletions = 0 },
                    new { filename = "logs/.gitkeep", status = "removed", additions = 0, deletions = 0 },
                }));

        var changes = await fixture.Reader.ReadChangesAsync(fixture.Target(), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, changes.Diffs[0].Availability);
        Assert.Equal("--- a/app/__init__.py\n+++ b/app/__init__.py\n", changes.Diffs[0].UnifiedDiff);
        Assert.Equal(FileDiffAvailability.Available, changes.Diffs[1].Availability);
        Assert.Equal("--- a/logs/.gitkeep\n+++ b/logs/.gitkeep\n", changes.Diffs[1].UnifiedDiff);
    }

    // A listing entry without a patch leaves the content of the file unknown, as for a binary file under a name that ProPR
    // does not know as binary, so its diff is unavailable. A renamed file without a patch and without changed lines kept
    // its content, and its diff has the file headers and no hunk.
    [Fact]
    public async Task ReadChangesAsync_EntryWithoutAPatch_IsUnavailableUnlessTheFileWasOnlyRenamed()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest()));
        fixture.Route(
            FilesPath, () => Json(
                new object[]
                {
                    new { filename = "build/module.wasm", status = "modified", additions = 0, deletions = 0 },
                    new { filename = "src/Sums.cs", previous_filename = "src/Totals/Sum.cs", status = "renamed", additions = 0, deletions = 0 },
                }));

        var changes = await fixture.Reader.ReadChangesAsync(fixture.Target(), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.ProviderUnavailable, changes.Diffs[0].Availability);
        Assert.Contains("binary files", changes.Diffs[0].Message, StringComparison.Ordinal);
        Assert.Equal(FileDiffAvailability.Available, changes.Diffs[1].Availability);
        Assert.Equal("--- a/src/Totals/Sum.cs\n+++ b/src/Sums.cs\n", changes.Diffs[1].UnifiedDiff);
    }

    [Fact]
    public async Task ReadFileDiffAsync_PullRequestHasANewHead_FailsWithAMessage()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(PullRequest(head: "pushed-sha")));
        fixture.Route(FilesPath, () => Json(ChangedFiles()));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadFileDiffAsync(
            fixture.Target(), new PullRequestViewRevision("head-sha", "base-sha"), new PullRequestViewChangedFile("src/Totals.cs", null, ChangeType.Edit),
            null, CancellationToken.None));

        Assert.Contains("new commits", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOverviewAsync_VerificationOfTheTokenIsRefused_ThrowsRefused()
    {
        var fixture = new Fixture();
        fixture.Route("/user", () => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadOverviewAsync(fixture.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, failure.Failure);
        Assert.DoesNotContain(fixture.Requests, request => request.Uri.Contains("/repos/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadOverviewAsync_GitHubLimitsTheRate_ThrowsThrottled()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadOverviewAsync(fixture.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Throttled, failure.Failure);
    }

    private static object PullRequest(bool draft = false, string head = "head-sha", int? changedFiles = null) => new
    {
        id = 9007,
        number = 7,
        title = "Fix totals",
        body = "Closes #3. ![chart](https://github.com/user-attachments/assets/chart)",
        state = "open",
        draft,
        merged_at = (DateTimeOffset?)null,
        html_url = "https://github.com/acme/shop/pull/7",
        user = new { login = "octo-author" },
        head = new { @ref = "feature/totals", sha = head },
        @base = new { @ref = "main", sha = "base-sha" },
        changed_files = changedFiles,
    };

    private static string Sha256(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    private static object[] ChangedFiles() =>
    [
        new { filename = "src/Totals.cs", status = "modified", sha = TotalsBlob, additions = 1, deletions = 1, patch = "@@ -1 +1 @@\n-old\n+new" },
        new
        {
            filename = "src/Sums.cs", previous_filename = "src/Totals/Sum.cs", status = "renamed", sha = SumsBlob.ToUpperInvariant(), additions = 1,
            deletions = 0, patch = "@@ -3,0 +4 @@\n+added",
        },
        new
        {
            filename = "src/Legacy.cs", status = "removed", sha = "0000000000000000000000000000000000000000", additions = 0, deletions = 2,
            patch = "@@ -1,2 +0,0 @@\n-a\n-b",
        },
        new { filename = "docs/logo.png", status = "added", additions = 0, deletions = 0 },
        new { filename = "data/huge.json", status = "modified", additions = 90000, deletions = 0 },
    ];

    private static object Review(long id, string login, string body, string state, DateTimeOffset? submittedAt) => new
    {
        id,
        user = new { login },
        body,
        state,
        submitted_at = submittedAt,
    };

    private static object Thread(string id, params object[] comments) => new
    {
        id,
        isResolved = false,
        path = "src/Totals.cs",
        line = 1,
        startLine = (int?)null,
        diffSide = "RIGHT",
        startDiffSide = (string?)null,
        comments = Comments(comments),
    };

    private static object Comments(params object[] nodes) => new { nodes };

    private static object ReviewComment(long databaseId, string login, string type, string body, DateTimeOffset publishedAt, DateTimeOffset? editedAt = null) =>
        new
        {
            databaseId,
            body,
            createdAt = publishedAt,
            publishedAt,
            lastEditedAt = editedAt,
            author = new Dictionary<string, string> { ["__typename"] = type, ["login"] = login },
        };

    private static HttpResponseMessage ReviewThreads(bool hasNextPage, string? endCursor, params object[] nodes) => Json(
        new { data = new { repository = new { pullRequest = new { reviewThreads = new { pageInfo = new { hasNextPage, endCursor }, nodes } } } } });

    private static HttpResponseMessage ReviewThreadsOfRepository(long databaseId) => Json(
        new
        {
            data = new
            {
                repository = new
                {
                    databaseId,
                    pullRequest = new
                        { reviewThreads = new { pageInfo = new { hasNextPage = false, endCursor = (string?)null }, nodes = Array.Empty<object>() } },
                },
            },
        });

    private static HttpResponseMessage ClosingIssues(bool hasNextPage, string? endCursor, params object[] nodes) => Json(
        new { data = new { repository = new { pullRequest = new { closingIssuesReferences = new { pageInfo = new { hasNextPage, endCursor }, nodes } } } } });

    private static HttpResponseMessage ClosingIssuesOfRepository(long databaseId, bool hasNextPage, string? endCursor, params object[] nodes) => Json(
        new
        {
            data = new
            {
                repository = new { databaseId, pullRequest = new { closingIssuesReferences = new { pageInfo = new { hasNextPage, endCursor }, nodes } } },
            },
        });

    private static HttpResponseMessage ThreadComments(bool hasNextPage, string? endCursor, params object[] nodes) => Json(
        new { data = new { node = new { comments = new { pageInfo = new { hasNextPage, endCursor }, nodes } } } });

    private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
    };

    // GitHub lists the commits of a pull request oldest first, so the reader reverses them.
    [Fact]
    public async Task ReadRevisionsAsync_ListsTheCommitsNewestFirst()
    {
        var fixture = new Fixture();
        fixture.Route(
            "/repos/acme/shop/pulls/7/commits?per_page=100&page=1",
            () => Json(
                new object[]
                {
                    new
                    {
                        sha = "c1",
                        commit = new
                        {
                            message = "Start", author = new { name = "Bob", date = "2026-12-01T09:00:00Z" },
                            committer = new { name = "Bob", date = "2026-12-01T09:00:00Z" },
                        },
                    },
                    new
                    {
                        sha = "c2",
                        commit = new
                        {
                            message = "Apply the discount\n\nThe rate is 15 percent.", author = new { name = "Alice", date = "2026-12-01T09:30:00Z" },
                            committer = new { name = "Alice", date = "2026-12-01T10:00:00Z" },
                        },
                    },
                }));

        var revisions = await fixture.Reader.ReadRevisionsAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(["c2", "c1"], revisions.Revisions.Select(revision => revision.HeadSha));
        Assert.Equal("Apply the discount", revisions.Revisions[0].Title);
        Assert.Equal("Alice", revisions.Revisions[0].Author);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), revisions.Revisions[0].CreatedAt);
        Assert.False(revisions.Truncated);
    }

    // GitHub lists at most 250 commits of a pull request and does not tell whether there are more, so a list of 250
    // commits counts as truncated.
    [Fact]
    public async Task ReadRevisionsAsync_TheLimitOfGitHub_ReportsTheListAsTruncated()
    {
        var fixture = new Fixture();
        foreach (var (page, count) in new[] { (1, 100), (2, 100), (3, 50) })
        {
            var commits = Enumerable.Range((page - 1) * 100, count)
                .Select(index => new { sha = $"c{index}", commit = new { message = $"Commit {index}" } })
                .ToArray();
            fixture.Route($"/repos/acme/shop/pulls/7/commits?per_page=100&page={page}", () => Json(commits));
        }

        var revisions = await fixture.Reader.ReadRevisionsAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(250, revisions.Revisions.Count);
        Assert.Equal("c249", revisions.Revisions[0].HeadSha);
        Assert.True(revisions.Truncated);
    }

    [Fact]
    public async Task ReadRevisionsAsync_PullRequestUnknownToGitHub_ThrowsNotFound()
    {
        var fixture = new Fixture();

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            fixture.Reader.ReadRevisionsAsync(fixture.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    private sealed class Fixture
    {
        private const string ApiBaseUrl = "https://api.github.com";

        private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
        private readonly List<(string Marker, Func<JsonElement, HttpResponseMessage> Respond)> _graphQl = [];
        private readonly Guid _clientId = Guid.NewGuid();
        private readonly Guid _connectionId = Guid.NewGuid();

        public Fixture()
        {
            var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
            var connection = new ClientScmConnectionCredentialDto(
                this._connectionId, this._clientId, ScmProvider.GitHub, host.HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken,
                "GitHub", "ghp_test", true);
            var connections = Substitute.For<IClientScmConnectionRepository>();
            connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>()).Returns(connection);
            this.Route("/user", () => Json(new { login = "meister-dev" }));

            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient("GitHubProvider").Returns(_ => new HttpClient(new Handler(this)));
            this.Reader = new GitHubPullRequestViewReader(
                new GitHubConnectionVerifier(connections, factory), factory, NullLogger<GitHubPullRequestViewReader>.Instance);
        }

        public GitHubPullRequestViewReader Reader { get; }

        public List<(string Uri, string? Authorization)> Requests { get; } = [];

        public List<JsonElement> GraphQlBodies { get; } = [];

        public PullRequestViewTarget Target(string repositoryId = "shop") => new(
            this._clientId, this._connectionId, ScmProvider.GitHub, "https://github.com", "https://github.com", "acme", repositoryId, 7);

        public void Route(string relativeUri, Func<HttpResponseMessage> respond) => this._routes[ApiBaseUrl + relativeUri] = respond;

        public void RouteGraphQl(string marker, Func<JsonElement, HttpResponseMessage> respond) => this._graphQl.Add((marker, respond));

        public void RouteEmptyConversation()
        {
            this.Route(IssueCommentsPath, () => Json(Array.Empty<object>()));
            this.Route(ReviewsPath, () => Json(Array.Empty<object>()));
        }

        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!.AbsoluteUri;
                fixture.Requests.Add((uri, request.Headers.Authorization?.ToString()));
                if (uri == ApiBaseUrl + "/graphql")
                {
                    using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                    var body = document.RootElement.Clone();
                    fixture.GraphQlBodies.Add(body);
                    var query = body.GetProperty("query").GetString()!;
                    var route = fixture._graphQl.FirstOrDefault(candidate => query.Contains(candidate.Marker, StringComparison.Ordinal));
                    return route.Respond?.Invoke(body) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return fixture._routes.TryGetValue(uri, out var respond) ? respond() : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }
    }
}
