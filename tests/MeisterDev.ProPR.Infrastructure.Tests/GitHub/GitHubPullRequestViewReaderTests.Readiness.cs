// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

// The GitHub readiness comes from the pull request and its reviews through REST, and from the merge state and the merge
// settings through GraphQL.
public sealed partial class GitHubPullRequestViewReaderTests
{
    private const string ReadinessReviewsPath = "/repos/acme/shop/pulls/7/reviews?per_page=100&page=1";

    [Fact]
    public async Task ReadReadinessAsync_ReadsTheVotes_TheBlockReasons_AndTheAllowedMergeMethods()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(ReadinessPullRequest(requested: ["erin"])));
        fixture.Route(
            ReadinessReviewsPath,
            () => Json(
                new object[]
                {
                    ReadinessReview(1, "octo-bob", "CHANGES_REQUESTED", "2026-12-01T09:00:00Z"),
                    ReadinessReview(2, "octo-bob", "APPROVED", "2026-12-01T10:00:00Z"),
                    ReadinessReview(3, "octo-carol", "APPROVED", "2026-12-01T09:30:00Z"),
                    ReadinessReview(4, "octo-carol", "DISMISSED", "2026-12-01T11:00:00Z"),
                    ReadinessReview(5, "octo-dave", "CHANGES_REQUESTED", "2026-12-01T09:00:00Z"),
                    ReadinessReview(6, "octo-dave", "COMMENTED", "2026-12-01T12:00:00Z"),
                    ReadinessReview(7, "octo-frank", "PENDING", null),
                }));
        fixture.RouteGraphQl(
            "ViewReadiness",
            _ => Json(ReadinessGraph("BLOCKED", "CHANGES_REQUESTED", "PENDING", squash: false)));

        var readiness = await fixture.Reader.ReadReadinessAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Open, readiness.State);
        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), readiness.Revision);
        Assert.Equal("feature/totals", readiness.SourceBranch);
        Assert.Equal("PR_kwDOAbCdEf4AAAAB", readiness.NodeId);
        Assert.Equal("octo-author", readiness.AuthorLogin);
        Assert.Equal(
            [
                new PullRequestReadinessReviewer("octo-bob", null, PullRequestVotes.Approve),
                new PullRequestReadinessReviewer("octo-dave", null, PullRequestVotes.RequestChanges),
                new PullRequestReadinessReviewer("octo-carol", null, null),
                new PullRequestReadinessReviewer("erin", null, null),
            ],
            readiness.Reviewers);
        Assert.Equal(PullRequestMergeability.Blocked, readiness.Mergeability);

        // The pending checks may include checks that the branch does not require, so they are information and no blocker.
        Assert.Equal(
            [new PullRequestReadinessBlocker(PullRequestBlockerKinds.ChangesRequested, "A reviewer requested changes")],
            readiness.Blockers);
        Assert.Equal("pending", readiness.ChecksState);
        Assert.Equal(["merge", "rebase"], readiness.MergeOptions.Strategies.Select(strategy => strategy.Name));
        Assert.Equal("merge", readiness.MergeOptions.DefaultStrategy);
        Assert.Equal(new PullRequestBranchDeletion(true, true, true), readiness.MergeOptions.DeleteSourceBranch);
        Assert.All(fixture.Requests, request => Assert.Equal("Bearer ghp_test", request.Authorization));
    }

    [Theory]
    [InlineData("CLEAN", "MERGEABLE", PullRequestMergeability.Mergeable, null)]
    [InlineData("UNSTABLE", "MERGEABLE", PullRequestMergeability.Mergeable, null)]
    [InlineData("DIRTY", "CONFLICTING", PullRequestMergeability.Conflicts, PullRequestBlockerKinds.Conflicts)]
    [InlineData("BEHIND", "MERGEABLE", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Behind)]
    [InlineData("DRAFT", "MERGEABLE", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Draft)]
    [InlineData("UNKNOWN", "UNKNOWN", PullRequestMergeability.Checking, null)]
    public async Task ReadReadinessAsync_MapsTheMergeStateOfGitHub(string mergeState, string mergeable, PullRequestMergeability expected, string? blocker)
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(ReadinessPullRequest()));
        fixture.Route(ReadinessReviewsPath, () => Json(Array.Empty<object>()));
        fixture.RouteGraphQl("ViewReadiness", _ => Json(ReadinessGraph(mergeState, null, "SUCCESS", mergeable: mergeable)));

        var readiness = await fixture.Reader.ReadReadinessAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(expected, readiness.Mergeability);
        Assert.Equal(blocker, readiness.Blockers.SingleOrDefault()?.Kind);
    }

    // GitHub reports the review decision apart from the merge state, so a conflict, an outdated branch or a draft does not
    // hide the missing approvals or the requested changes.
    [Theory]
    [InlineData(
        "DIRTY", "CONFLICTING", "REVIEW_REQUIRED", PullRequestMergeability.Conflicts, PullRequestBlockerKinds.Conflicts, PullRequestBlockerKinds.Approvals)]
    [InlineData(
        "UNKNOWN", "CONFLICTING", "CHANGES_REQUESTED", PullRequestMergeability.Conflicts, PullRequestBlockerKinds.Conflicts,
        PullRequestBlockerKinds.ChangesRequested)]
    [InlineData(
        "BEHIND", "MERGEABLE", "CHANGES_REQUESTED", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Behind, PullRequestBlockerKinds.ChangesRequested)]
    [InlineData("DRAFT", "MERGEABLE", "REVIEW_REQUIRED", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Draft, PullRequestBlockerKinds.Approvals)]
    public async Task ReadReadinessAsync_KeepsTheReviewBlockersNextToTheMergeState(
        string mergeState,
        string mergeable,
        string reviewDecision,
        PullRequestMergeability expected,
        string first,
        string second)
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(ReadinessPullRequest()));
        fixture.Route(ReadinessReviewsPath, () => Json(Array.Empty<object>()));
        fixture.RouteGraphQl("ViewReadiness", _ => Json(ReadinessGraph(mergeState, reviewDecision, "SUCCESS", mergeable: mergeable)));

        var readiness = await fixture.Reader.ReadReadinessAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(expected, readiness.Mergeability);
        Assert.Equal([first, second], readiness.Blockers.Select(blocker => blocker.Kind));
    }

    [Fact]
    public async Task ReadReadinessAsync_ReportsFailedChecksOfAnUnstablePullRequestAsInformation()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(ReadinessPullRequest()));
        fixture.Route(ReadinessReviewsPath, () => Json(Array.Empty<object>()));
        fixture.RouteGraphQl("ViewReadiness", _ => Json(ReadinessGraph("UNSTABLE", null, "FAILURE")));

        var readiness = await fixture.Reader.ReadReadinessAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(PullRequestMergeability.Mergeable, readiness.Mergeability);
        Assert.Empty(readiness.Blockers);
        Assert.Equal("failure", readiness.ChecksState);
    }

    [Fact]
    public async Task ReadReadinessAsync_NamesABranchRule_WhenTheReviewDecisionDoesNotExplainTheBlock()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(ReadinessPullRequest(headRepositoryId: 99)));
        fixture.Route(ReadinessReviewsPath, () => Json(Array.Empty<object>()));
        fixture.RouteGraphQl("ViewReadiness", _ => Json(ReadinessGraph("BLOCKED", "APPROVED", "FAILURE")));

        var readiness = await fixture.Reader.ReadReadinessAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Policy, "A branch rule blocks the merge"), Assert.Single(readiness.Blockers));
        Assert.Equal("failure", readiness.ChecksState);
        Assert.True(readiness.SourceIsFork);
        Assert.Equal(new PullRequestBranchDeletion(false, false, false), readiness.MergeOptions.DeleteSourceBranch);
    }

    [Fact]
    public async Task ReadReadinessAsync_ReportsARefusedQuery()
    {
        var fixture = new Fixture();
        fixture.Route(PullRequestPath, () => Json(ReadinessPullRequest()));
        fixture.Route(ReadinessReviewsPath, () => Json(Array.Empty<object>()));
        fixture.RouteGraphQl("ViewReadiness", _ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadReadinessAsync(fixture.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, failure.Failure);
    }

    private static object ReadinessPullRequest(string[]? requested = null, long headRepositoryId = 41) => new
    {
        id = 9007,
        node_id = "PR_kwDOAbCdEf4AAAAB",
        number = 7,
        title = "Fix totals",
        body = "",
        state = "open",
        draft = false,
        merged_at = (DateTimeOffset?)null,
        html_url = "https://github.com/acme/shop/pull/7",
        user = new { login = "octo-author" },
        head = new { @ref = "feature/totals", sha = "head-sha", repo = new { id = headRepositoryId } },
        @base = new { @ref = "main", sha = "base-sha", repo = new { id = 41 } },
        requested_reviewers = (requested ?? []).Select(login => new { login }).ToArray(),
    };

    private static object ReadinessReview(long id, string login, string state, string? submittedAt) => new
    {
        id,
        user = new { login },
        body = "",
        state,
        submitted_at = submittedAt,
    };

    private static object ReadinessGraph(string mergeState, string? reviewDecision, string checks, bool squash = true, string mergeable = "MERGEABLE") => new
    {
        data = new
        {
            repository = new
            {
                databaseId = 41,
                mergeCommitAllowed = true,
                squashMergeAllowed = squash,
                rebaseMergeAllowed = true,
                deleteBranchOnMerge = true,
                pullRequest = new
                {
                    mergeable,
                    mergeStateStatus = mergeState,
                    reviewDecision,
                    commits = new { nodes = new[] { new { commit = new { statusCheckRollup = new { state = checks } } } } },
                },
            },
        },
    };
}
