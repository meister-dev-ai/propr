// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>Where the content of the PR view comes from.</summary>
public enum PullRequestViewContentSource
{
    /// <summary>The request read the provider.</summary>
    Live = 0,

    /// <summary>The temporary copy that an earlier request read from the provider within the freshness interval.</summary>
    Copy = 1,

    /// <summary>
    ///     ProPR could not read live, and the content comes from the data it retained: the retained threads for the
    ///     conversation, and the pull request list or the newest review job for the overview.
    /// </summary>
    Retained = 2,

    /// <summary>ProPR could not read live and retained no data.</summary>
    Unavailable = 3,
}

/// <summary>Why ProPR could not read a pull request live for the PR view.</summary>
public enum PullRequestViewLiveFailure
{
    /// <summary>No crawl or webhook configuration and no enabled scope of the client covers the repository.</summary>
    NotCovered = 0,

    /// <summary>The client has no active source control connection for the provider and host of the pull request.</summary>
    NoConnection = 1,

    /// <summary>The provider does not know the pull request or the repository.</summary>
    NotFound = 2,

    /// <summary>The provider refused the credentials of the connection.</summary>
    Refused = 3,

    /// <summary>The provider limited the rate of requests.</summary>
    Throttled = 4,

    /// <summary>The provider answered with an error, or the answer could not be read.</summary>
    Failed = 5,
}

/// <summary>The overview of a pull request in one client, with the values of a live read when there is one.</summary>
/// <param name="Overview">The overview from the pull request list and the review jobs of the client.</param>
/// <param name="Live">The overview from the provider or from the copy, or null when ProPR could not read live.</param>
/// <param name="Source">Where <paramref name="Live" /> comes from, or <see cref="PullRequestViewContentSource.Retained" /> without it.</param>
/// <param name="ReadAt">When the provider was read, or null without a live overview.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null after a live read or a current copy.</param>
public sealed record PullRequestViewOverviewContent(
    PullRequestViewOverview Overview,
    PullRequestViewLiveOverview? Live,
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure);

/// <summary>The conversation of a pull request in one client.</summary>
/// <param name="Source">Where the threads come from.</param>
/// <param name="ReadAt">
///     When the provider was read for live and copied threads; for retained threads, the newest time at which ProPR
///     retained one of them; null otherwise.
/// </param>
/// <param name="LiveFailure">Why ProPR could not read live, or null after a live read or a current copy.</param>
/// <param name="Threads">The threads, ordered by their first comment.</param>
public sealed record PullRequestViewThreadsContent(
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    IReadOnlyList<PullRequestViewThread> Threads);

/// <summary>The state of a pull request in one client, without content, for the polling of the PR view.</summary>
/// <param name="Source">Where the summary comes from.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null after a live read or a current copy.</param>
/// <param name="Revision">The revision of the newest overview read.</param>
/// <param name="Threads">The summary of the conversation, or null when it is unknown.</param>
/// <param name="OverviewReadAt">When the newest overview read began.</param>
/// <param name="ThreadsReadAt">When the newest conversation read began.</param>
/// <param name="OverviewStamp">A hash of the overview read from the provider, or null when it is unknown.</param>
/// <param name="RetainedStamp">
///     A hash of the overview values that come from the pull request list and the review jobs of the client, such as the
///     latest review, the build status and the votes, or null when it is unknown.
/// </param>
public sealed record PullRequestViewState(
    PullRequestViewContentSource Source,
    PullRequestViewLiveFailure? LiveFailure,
    PullRequestViewRevision Revision,
    PullRequestViewThreadSummary? Threads,
    DateTimeOffset? OverviewReadAt,
    DateTimeOffset? ThreadsReadAt,
    string? OverviewStamp = null,
    string? RetainedStamp = null)
{
    /// <summary>
    ///     A value that changes whenever the content that the PR view shows changes: the overview with its title,
    ///     description and linked items, the values of the pull request list and the review jobs, the conversation, the
    ///     revision or the reason why ProPR cannot read live.
    /// </summary>
    public string Stamp => this.LiveFailure is { } failure
        ? $"unavailable:{failure}|{this.RetainedStamp}"
        : $"{this.Revision.Key}|{this.OverviewStamp}|{this.RetainedStamp}|{this.Threads?.Stamp}";
}

/// <summary>Whether ProPR answered a request for the changes of a pull request, and otherwise why not.</summary>
public enum PullRequestViewChangesOutcome
{
    /// <summary>The answer holds the changes, or the reason why ProPR could not read them live.</summary>
    Answered = 0,

    /// <summary>
    ///     The comparison commit is neither the head commit of a completed ProPR review of the pull request in the client
    ///     nor a revision in the revision list of the pull request.
    /// </summary>
    UnknownComparison = 1,

    /// <summary>The requested revision is no longer the current revision of the pull request.</summary>
    RevisionChanged = 2,

    /// <summary>The pull request does not change the requested file in the requested revision.</summary>
    FileNotChanged = 3,

    /// <summary>The requested commit is not in the commit list of the pull request.</summary>
    UnknownCommit = 4,
}

/// <summary>The changed files of a pull request in one client.</summary>
/// <param name="Outcome">Whether ProPR answered the request, and otherwise why not.</param>
/// <param name="Source">Where the files come from: the provider, the copy, or nowhere when ProPR could not read live.</param>
/// <param name="ReadAt">When the provider was read, or null without a live read.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, as the operator reads it, or null.</param>
/// <param name="Revision">The revision that the files belong to; <see cref="PullRequestViewRevision.None" /> without a live read.</param>
/// <param name="CompareTo">The head commit of the earlier revision that the files are compared with, or null.</param>
/// <param name="LastReviewedHeadSha">
///     The head commit of the newest completed ProPR review of the pull request in the client, which a comparison with
///     the last review uses, or null when the client has no completed review of it.
/// </param>
/// <param name="Files">The changed files in the order of the provider.</param>
/// <param name="Commit">The commit of the pull request whose changes the files are, or null for the changes of the pull request.</param>
/// <param name="CommitParent">The first parent of <paramref name="Commit" />, which its changes are compared with, or null.</param>
public sealed record PullRequestViewFilesContent(
    PullRequestViewChangesOutcome Outcome,
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    PullRequestViewRevision Revision,
    string? CompareTo,
    string? LastReviewedHeadSha,
    IReadOnlyList<PullRequestViewChangedFile> Files,
    string? Commit = null,
    string? CommitParent = null);

/// <summary>The diff of one changed file of a pull request in one client.</summary>
/// <param name="Outcome">Whether ProPR answered the request, and otherwise why not.</param>
/// <param name="Source">Where the diff comes from: the provider, the copy, or nowhere when ProPR could not read live.</param>
/// <param name="ReadAt">When the provider was read, or null without a live read.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, as the operator reads it, or null.</param>
/// <param name="Revision">
///     The revision of the diff, and for <see cref="PullRequestViewChangesOutcome.RevisionChanged" /> the current revision
///     of the pull request; <see cref="PullRequestViewRevision.None" /> without a live read.
/// </param>
/// <param name="CompareTo">The head commit of the earlier revision that the diff is compared with, or null.</param>
/// <param name="Diff">The diff, or null when ProPR did not answer or could not read live.</param>
/// <param name="Commit">The commit of the pull request whose change of the file the diff shows, or null for the pull request.</param>
public sealed record PullRequestViewFileDiffContent(
    PullRequestViewChangesOutcome Outcome,
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    PullRequestViewRevision Revision,
    string? CompareTo,
    PullRequestViewFileDiff? Diff,
    string? Commit = null);

/// <summary>The outcome of a forced refresh of the copy of a pull request.</summary>
/// <param name="State">The state after the refresh, or null when the refresh was refused.</param>
/// <param name="RetryAfter">How long the caller waits before the next refresh, when the refresh was refused.</param>
public sealed record PullRequestViewRefresh(PullRequestViewState? State, TimeSpan? RetryAfter);

/// <summary>The revisions of a pull request in one client.</summary>
/// <param name="Source">Where the revisions come from: the provider, the copy, or nowhere when ProPR could not read live.</param>
/// <param name="ReadAt">When the provider was read, or null without a live read.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, as the operator reads it, or null.</param>
/// <param name="Revision">The current revision of the pull request; <see cref="PullRequestViewRevision.None" /> without a live read.</param>
/// <param name="Revisions">The iterations or commits, newest first.</param>
/// <param name="Truncated">Whether the pull request has more revisions than the list holds.</param>
public sealed record PullRequestViewRevisionsContent(
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    PullRequestViewRevision Revision,
    IReadOnlyList<PullRequestViewRevisionEntry> Revisions,
    bool Truncated);

/// <summary>The commits of a pull request in one client.</summary>
/// <param name="Source">Where the commits come from: the provider, the copy, or nowhere when ProPR could not read live.</param>
/// <param name="ReadAt">When the provider was read, or null without a live read.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, as the operator reads it, or null.</param>
/// <param name="Revision">The current revision of the pull request; <see cref="PullRequestViewRevision.None" /> without a live read.</param>
/// <param name="Commits">The commits in the order of the provider.</param>
/// <param name="Truncated">Whether the pull request has more commits than the list holds.</param>
public sealed record PullRequestViewCommitsContent(
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    PullRequestViewRevision Revision,
    IReadOnlyList<PullRequestViewCommit> Commits,
    bool Truncated);
