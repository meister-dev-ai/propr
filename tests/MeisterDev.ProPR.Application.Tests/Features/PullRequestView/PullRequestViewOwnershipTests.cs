// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The live conversation marks ProPR's comments as the retained threads do: by the account of the connection and by
///     the provenance of posted comments.
/// </summary>
public sealed class PullRequestViewOwnershipTests
{
    private static readonly Guid JobId = Guid.Parse("0e0e0e0e-0000-4000-8000-000000000005");

    [Fact]
    public void MarksTheCommentsOfTheConnectionAccountAndTheCommentsWithProvenance()
    {
        var ownership = ThreadOwnershipResolver.Create(
            [new PostedCommentOriginRow(null, "21", JobId)], new ThreadOwnerIdentity(Login: "propr-bot"), ProviderCommentIdScope.PullRequest);
        var threads = new[]
        {
            Thread("t1", PullRequestViewThreadKind.File, Comment("11", "propr-bot"), Comment("12", "alice")),
            Thread("t2", PullRequestViewThreadKind.General, Comment("21", "former-bot")),
        };

        var marked = PullRequestViewOwnership.Mark(threads, ownership).Threads;

        Assert.Equal([true, false], marked[0].Comments.Select(comment => comment.IsAiAuthored));
        Assert.Null(marked[0].Comments[0].OriginatingJobId);
        Assert.True(marked[1].Comments[0].IsAiAuthored);
        Assert.Equal(JobId, marked[1].Comments[0].OriginatingJobId);
    }

    // The provider writes system entries itself, so they are never ProPR's, and the first comment that is no system
    // entry decides the thread.
    [Fact]
    public void LeavesSystemEntriesUnmarked()
    {
        var ownership = ThreadOwnershipResolver.Create([], new ThreadOwnerIdentity(Login: "propr-bot"), ProviderCommentIdScope.Thread);
        var threads = new[]
        {
            Thread("t1", PullRequestViewThreadKind.Activity, Comment("1", "propr-bot") with { IsSystem = true }),
        };

        var marked = PullRequestViewOwnership.Mark(threads, ownership).Threads;

        Assert.False(Assert.Single(marked[0].Comments).IsAiAuthored);
    }

    // Reviews and comments are counted apart, so a review whose number equals that of a comment ProPR posted is not
    // ProPR's. The account still recognizes ProPR's own review.
    [Fact]
    public void DecidesAReviewSummaryByTheAccountAlone()
    {
        var ownership = ThreadOwnershipResolver.Create(
            [new PostedCommentOriginRow(null, "5", JobId)], new ThreadOwnerIdentity(Login: "propr-bot"), ProviderCommentIdScope.PullRequest);
        var threads = new[]
        {
            Thread("review-5", PullRequestViewThreadKind.ReviewSummary, Comment("5", "alice")),
            Thread("review-6", PullRequestViewThreadKind.ReviewSummary, Comment("6", "propr-bot")),
        };

        var marked = PullRequestViewOwnership.Mark(threads, ownership).Threads;

        Assert.False(marked[0].Comments[0].IsAiAuthored);
        Assert.Null(marked[0].Comments[0].OriginatingJobId);
        Assert.True(marked[1].Comments[0].IsAiAuthored);
    }

    private static PullRequestViewThread Thread(string id, PullRequestViewThreadKind kind, params PullRequestViewComment[] comments) =>
        new(id, kind == PullRequestViewThreadKind.ReviewSummary ? null : id, kind, null, null, null, DateTimeOffset.UnixEpoch, comments);

    private static PullRequestViewComment Comment(string id, string login) =>
        new(id, login, login, null, false, DateTimeOffset.UnixEpoch, null, "Text");
}
