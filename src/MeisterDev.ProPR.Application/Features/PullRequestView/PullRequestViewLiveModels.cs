// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The revision of a pull request as the provider reported it in a live read.</summary>
/// <param name="HeadSha">The head commit of the source branch.</param>
/// <param name="BaseSha">The commit of the target branch that the pull request is compared with.</param>
/// <param name="Iteration">The number of the newest Azure DevOps iteration; null for the other providers.</param>
public sealed record PullRequestViewRevision(string? HeadSha, string? BaseSha, int? Iteration = null)
{
    /// <summary>No revision is known.</summary>
    public static PullRequestViewRevision None { get; } = new(null, null);

    /// <summary>The key of the revision: head commit, base commit and iteration, separated by colons.</summary>
    public string Key => $"{this.HeadSha}:{this.BaseSha}:{this.Iteration}";
}

/// <summary>A work item or issue linked to a pull request, as the Conversation tab of the PR view lists it.</summary>
/// <param name="Key">The provider identifier of the item, such as the work item id or the issue number.</param>
/// <param name="Type">The type of the item, such as <c>Bug</c>, <c>User Story</c> or <c>Issue</c>.</param>
/// <param name="Title">The title of the item.</param>
/// <param name="State">The state of the item as the provider names it, or null when the provider returned none.</param>
/// <param name="Url">The address of the item at the provider.</param>
public sealed record PullRequestViewLinkedItem(string Key, string Type, string Title, string? State, string? Url);

/// <summary>The overview of a pull request as a live read of the provider returned it.</summary>
/// <param name="Title">The title.</param>
/// <param name="Description">The description in the markup of the provider, or null when the pull request has none.</param>
/// <param name="State">Open, draft, merged or closed.</param>
/// <param name="Author">The author, when the provider names one.</param>
/// <param name="SourceBranch">The source branch without the <c>refs/heads/</c> prefix.</param>
/// <param name="TargetBranch">The target branch without the <c>refs/heads/</c> prefix.</param>
/// <param name="WebUrl">The address of the pull request at the provider.</param>
/// <param name="Revision">The head and base revision.</param>
/// <param name="LinkedItems">The linked work items or issues, empty when the provider returned none or their read failed.</param>
public sealed record PullRequestViewLiveOverview(
    string Title,
    string? Description,
    CodeReviewState State,
    PullRequestIndexPerson? Author,
    string? SourceBranch,
    string? TargetBranch,
    string? WebUrl,
    PullRequestViewRevision Revision,
    IReadOnlyList<PullRequestViewLinkedItem> LinkedItems);

/// <summary>What a thread of the conversation of a pull request is.</summary>
public enum PullRequestViewThreadKind
{
    /// <summary>A discussion on the pull request as a whole, such as a general comment or an issue comment.</summary>
    General = 0,

    /// <summary>A discussion anchored to a file, and usually to a line of it.</summary>
    File = 1,

    /// <summary>The body of a GitHub or Forgejo review, which the reviewer wrote when submitting the review.</summary>
    ReviewSummary = 2,

    /// <summary>Entries that the provider wrote itself, such as a vote, a push or a change of state.</summary>
    Activity = 3,
}

/// <summary>A comment of the conversation of a pull request, as a live read returned it.</summary>
/// <param name="CommentId">The provider identifier of the comment, or of the review for a review summary.</param>
/// <param name="AuthorLogin">The login or unique name of the author, when the provider names one.</param>
/// <param name="AuthorDisplayName">The display name of the author, or the login when the provider has no display name.</param>
/// <param name="AuthorId">
///     The identity under which ProPR recognizes the author as its own account: the identity GUID on Azure DevOps, and a
///     GUID derived from the login on the other providers, as the thread readers of the review pipeline derive it. It is
///     not returned by the API.
/// </param>
/// <param name="IsSystem">Whether the provider wrote the comment itself to record an activity.</param>
/// <param name="PublishedAt">When the comment was published.</param>
/// <param name="EditedAt">When the comment was last edited, or null when the provider records no later edit.</param>
/// <param name="Body">The text of the comment in the markup of the provider.</param>
public sealed record PullRequestViewComment(
    string CommentId,
    string? AuthorLogin,
    string AuthorDisplayName,
    Guid? AuthorId,
    bool IsSystem,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? EditedAt,
    string Body)
{
    /// <summary>Whether ProPR posted the comment, decided as for the retained threads.</summary>
    public bool IsAiAuthored { get; init; }

    /// <summary>The review job or mention reply job that posted the comment, when its provenance is recorded.</summary>
    public Guid? OriginatingJobId { get; init; }

    /// <summary>
    ///     For a Forgejo review comment, the review whose comment listing returned it; null for every other comment. Forgejo
    ///     deletes a review comment only through its review. It is not returned by the API.
    /// </summary>
    public string? ReviewId { get; init; }
}

/// <summary>A thread of the conversation of a pull request, as a live read returned it.</summary>
/// <param name="ThreadId">
///     The key of the thread within the conversation: the provider thread identifier where the provider has one, and
///     otherwise a key that the reader builds, such as <c>comment-42</c> for an issue comment or <c>review-7</c> for a
///     review summary.
/// </param>
/// <param name="ProviderThreadId">
///     The identifier of the thread at the provider, or null when the provider has no thread object for it. The ownership
///     and provenance lookups use it.
/// </param>
/// <param name="Kind">What the thread is.</param>
/// <param name="FilePath">The path of the file the thread is anchored to, or null.</param>
/// <param name="Line">
///     The line on the new side of the file that the thread is anchored to, and for a range of lines its last line; null
///     for a thread on the old side and for a thread without a line.
/// </param>
/// <param name="Status">
///     The status of the thread as the provider names it, such as <c>Active</c> or <c>Fixed</c>, or null when the
///     provider has no status for this kind of thread.
/// </param>
/// <param name="UpdatedAt">When the thread last changed, as the provider reports it, or null.</param>
/// <param name="Comments">The comments in publication order.</param>
/// <param name="ReviewState">
///     For a review summary, the state of the review as the provider names it, such as <c>APPROVED</c> or
///     <c>CHANGES_REQUESTED</c>; null for other threads.
/// </param>
/// <param name="OldLine">
///     For a thread on the old side of the file, the line on the old side, and for a range of lines its last line; null
///     otherwise.
/// </param>
/// <param name="StartLine">
///     For a thread on a range of lines, the first line of the range on the side of the thread; null for a thread on one
///     line.
/// </param>
public sealed record PullRequestViewThread(
    string ThreadId,
    string? ProviderThreadId,
    PullRequestViewThreadKind Kind,
    string? FilePath,
    int? Line,
    string? Status,
    DateTimeOffset? UpdatedAt,
    IReadOnlyList<PullRequestViewComment> Comments,
    string? ReviewState = null,
    int? OldLine = null,
    int? StartLine = null);

/// <summary>The conversation of a pull request as a live read returned it.</summary>
/// <param name="Threads">The threads, general comments, review summaries and activity entries.</param>
public sealed record PullRequestViewConversation(IReadOnlyList<PullRequestViewThread> Threads);

/// <summary>A file that a pull request changes, as a live read of the provider listed it.</summary>
/// <param name="Path">The path of the file at the head; for a deleted file, its path at the base.</param>
/// <param name="OriginalPath">The path of a renamed file at the base, or null for a file that was not renamed.</param>
/// <param name="ChangeType">Whether the pull request adds, edits, deletes or renames the file.</param>
/// <param name="Additions">The number of added lines, or null when the listing of the provider holds no line counts.</param>
/// <param name="Deletions">The number of deleted lines, or null when the listing of the provider holds no line counts.</param>
/// <param name="DiffVersion">
///     The version of the diff of the file, which stays the same while the pull request changes the file in the same way,
///     also after a rebase or a force push: for Azure DevOps the Git objects of both sides, for GitHub the Git object at the
///     head and a hash of the patch, and for GitLab a hash of the diff. Null when the listing holds no diff of the file, and
///     for Forgejo, whose listing holds no patch.
/// </param>
public sealed record PullRequestViewChangedFile(
    string Path,
    string? OriginalPath,
    ChangeType ChangeType,
    int? Additions = null,
    int? Deletions = null,
    string? DiffVersion = null);

/// <summary>The diff of one changed file, as a live read of the provider returned or built it.</summary>
/// <param name="Path">The path of the file at the head; for a deleted file, its path at the base.</param>
/// <param name="OriginalPath">The path of a renamed file at the base, or null.</param>
/// <param name="ChangeType">Whether the pull request adds, edits, deletes or renames the file.</param>
/// <param name="Availability">
///     One of the values of <see cref="FileDiffAvailability" />: whether the diff is available, and otherwise why not.
/// </param>
/// <param name="UnifiedDiff">The diff in unified format with file headers, or null when it is not available.</param>
/// <param name="Message">Why the diff is not available, as the operator reads it, or null.</param>
/// <param name="Additions">The number of added lines, or null when the diff is not available.</param>
/// <param name="Deletions">The number of deleted lines, or null when the diff is not available.</param>
public sealed record PullRequestViewFileDiff(
    string Path,
    string? OriginalPath,
    ChangeType ChangeType,
    string Availability,
    string? UnifiedDiff,
    string? Message,
    int? Additions,
    int? Deletions);

/// <summary>The changes of a pull request as a live read of the provider returned them.</summary>
/// <param name="Revision">The revision that the listing belongs to.</param>
/// <param name="Files">The changed files in the order of the provider.</param>
/// <param name="Diffs">
///     The diffs that the listing of the provider held, one per file, for the providers whose listing holds a patch per
///     file; empty for the other providers, whose diffs ProPR builds on request.
/// </param>
public sealed record PullRequestViewChanges(
    PullRequestViewRevision Revision,
    IReadOnlyList<PullRequestViewChangedFile> Files,
    IReadOnlyList<PullRequestViewFileDiff> Diffs);

/// <summary>A revision of a pull request, as the revision list of the PR view lists it.</summary>
/// <param name="HeadSha">The commit; for an Azure DevOps iteration, the head commit of the iteration.</param>
/// <param name="Iteration">The number of the Azure DevOps iteration; null for the other providers.</param>
/// <param name="Title">The first line of the commit message or the description of the iteration, or null.</param>
/// <param name="Author">The name of the author of the commit or the iteration, or null.</param>
/// <param name="CreatedAt">When the commit was made or the iteration was created, or null.</param>
public sealed record PullRequestViewRevisionEntry(string HeadSha, int? Iteration, string? Title, string? Author, DateTimeOffset? CreatedAt);

/// <summary>The revisions of a pull request as a live read of the provider returned them, newest first.</summary>
/// <param name="Revisions">
///     The iterations of an Azure DevOps pull request, or the commits of a GitHub, GitLab or Forgejo pull request, newest
///     first and at most <see cref="MaxRevisions" />.
/// </param>
/// <param name="Truncated">Whether the pull request has more revisions than the list holds.</param>
public sealed record PullRequestViewRevisions(IReadOnlyList<PullRequestViewRevisionEntry> Revisions, bool Truncated)
{
    /// <summary>The number of revisions that the list holds at most. GitHub lists at most 250 commits of a pull request.</summary>
    public const int MaxRevisions = 250;

    /// <summary>Whether the list holds the commit, compared without case.</summary>
    /// <param name="commit">The commit.</param>
    public bool Contains(string commit) =>
        this.Revisions.Any(revision => string.Equals(revision.HeadSha, commit, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A commit of a pull request, as the Commits tab of the PR view lists it.</summary>
/// <param name="Sha">The full hash of the commit.</param>
/// <param name="Parents">
///     The full hashes of the parent commits, the first parent first; empty when the listing of the provider names no
///     parents, as the listings of Azure DevOps and GitLab do.
/// </param>
/// <param name="Message">The commit message, or null when the provider returns none.</param>
/// <param name="MessageTruncated">Whether the provider shortened the message in its listing, as Azure DevOps does with long messages.</param>
/// <param name="AuthorName">The name of the author of the commit, or null.</param>
/// <param name="AuthoredAt">When the author made the commit, or null.</param>
public sealed record PullRequestViewCommit(
    string Sha,
    IReadOnlyList<string> Parents,
    string? Message,
    bool MessageTruncated,
    string? AuthorName,
    DateTimeOffset? AuthoredAt);

/// <summary>The commits of a pull request as a live read of the provider returned them, in the order of the provider.</summary>
/// <param name="Commits">
///     The commits in the order of the provider: GitHub lists the oldest commit first, Azure DevOps, GitLab and Forgejo the
///     newest. The list holds at most <see cref="MaxCommits" />.
/// </param>
/// <param name="Truncated">Whether the pull request has more commits than the list holds.</param>
public sealed record PullRequestViewCommits(IReadOnlyList<PullRequestViewCommit> Commits, bool Truncated)
{
    /// <summary>The number of commits that the list holds at most. GitHub lists at most 250 commits of a pull request.</summary>
    public const int MaxCommits = 250;

    /// <summary>Returns the commit with the given hash, compared without case, or null when the list does not hold it.</summary>
    /// <param name="commit">The full hash of the commit.</param>
    public PullRequestViewCommit? Find(string commit) =>
        this.Commits.FirstOrDefault(candidate => string.Equals(candidate.Sha, commit, StringComparison.OrdinalIgnoreCase));
}
