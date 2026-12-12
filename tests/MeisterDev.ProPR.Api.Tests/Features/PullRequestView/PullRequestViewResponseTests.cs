// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>The overview answer of the PR view, built from the retained overview and a live read.</summary>
public sealed class PullRequestViewResponseTests
{
    private static readonly PullRequestViewOverview Retained = new(
        new PullRequestIdentity(ScmProvider.GitHub, "https://github.com", "acme/shop", 42),
        new PullRequestViewCoordinates(Guid.NewGuid(), "Acme", "https://github.com/acme", "acme", "acme/shop"),
        PullRequestViewSource.Index, "acme", "acme/shop", "shop", "Retained title", CodeReviewState.Open,
        new PullRequestIndexPerson("alice", "Alice"), null, null, null, "feature", "main", "head", "https://github.com/acme/shop/pull/42",
        PullRequestBuildStatus.None, [],
        PullRequestVoteSummary.None, null, [], false, null, null, PullRequestReviewActivity.None);

    // GitHub returns no login for a deleted account. The live read then has no author, and the answer shows none
    // instead of the author that the pull request list retained.
    [Fact]
    public void KeepsANullAuthorOfALiveRead()
    {
        var live = new PullRequestViewLiveOverview(
            "Live title", null, CodeReviewState.Open, null, "feature", "main", null, new PullRequestViewRevision("head", "base"), []);

        var response = PullRequestViewResponse.From(
            new PullRequestViewOverviewContent(Retained, live, PullRequestViewContentSource.Live, DateTimeOffset.UnixEpoch, null));

        Assert.Null(response.Author);
        Assert.Equal("Live title", response.Title);
    }

    [Fact]
    public void ShowsTheRetainedAuthor_WithoutALiveRead()
    {
        var response = PullRequestViewResponse.From(
            new PullRequestViewOverviewContent(Retained, null, PullRequestViewContentSource.Retained, null, PullRequestViewLiveFailure.Failed));

        Assert.Equal("alice", response.Author!.Login);
    }

    // A live read without a source branch, target branch, head commit or address leaves the value empty, so an older
    // retained head commit is never presented as the head of the live read.
    [Fact]
    public void KeepsTheNullBranchesHeadAndAddressOfALiveRead()
    {
        var live = new PullRequestViewLiveOverview(
            "Live title", null, CodeReviewState.Open, null, null, null, null, new PullRequestViewRevision(null, "base"), []);

        var response = PullRequestViewResponse.From(
            new PullRequestViewOverviewContent(Retained, live, PullRequestViewContentSource.Live, DateTimeOffset.UnixEpoch, null));

        Assert.Null(response.SourceBranch);
        Assert.Null(response.TargetBranch);
        Assert.Null(response.HeadSha);
        Assert.Null(response.WebUrl);
    }

    // An older review still runs, an older review waits for budget and so is active without running, or every review has
    // finished. The answer reports the activity with a live read and without one, because the activity comes from the
    // review jobs and not from the provider.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void ReportsTheActivityOfTheReviews_WithAndWithoutALiveRead(bool active, bool running)
    {
        var overview = Retained with { ReviewActivity = new PullRequestReviewActivity(active, running) };
        var live = new PullRequestViewLiveOverview(
            "Live title", null, CodeReviewState.Open, null, "feature", "main", null, new PullRequestViewRevision("head", "base"), []);

        var withLive = PullRequestViewResponse.From(
            new PullRequestViewOverviewContent(overview, live, PullRequestViewContentSource.Live, DateTimeOffset.UnixEpoch, null));
        var retained = PullRequestViewResponse.From(
            new PullRequestViewOverviewContent(overview, null, PullRequestViewContentSource.Retained, null, PullRequestViewLiveFailure.Failed));

        Assert.Equal((active, running), (withLive.HasActiveReview, withLive.HasRunningReview));
        Assert.Equal((active, running), (retained.HasActiveReview, retained.HasRunningReview));
    }

    [Fact]
    public void ShowsTheRetainedBranchesHeadAndAddress_WithoutALiveRead()
    {
        var response = PullRequestViewResponse.From(
            new PullRequestViewOverviewContent(Retained, null, PullRequestViewContentSource.Retained, null, PullRequestViewLiveFailure.Failed));

        Assert.Equal("feature", response.SourceBranch);
        Assert.Equal("main", response.TargetBranch);
        Assert.Equal("head", response.HeadSha);
        Assert.Equal("https://github.com/acme/shop/pull/42", response.WebUrl);
    }
}
