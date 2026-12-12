// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Stores the temporary copies of pull requests that the PR view read live, encrypted, shared by every instance of
///     ProPR through the database.
/// </summary>
/// <remarks>
///     A copy belongs to one client, one source control connection and one pull request, and holds parts such as the
///     overview and the conversation. One instance at a time reads the provider for a copy: it holds the lease of the copy
///     until it stores the part or releases the lease, and the other instances wait. A stored part counts as read at the
///     time its lease began, so a read that began before a forced refresh does not satisfy the refresh. Every claim and
///     every touch counts as a view, and the store writes the view time when the stored one is older than
///     <see cref="PullRequestViewCopyOptions.ViewedWriteInterval" />. The purge takes the same lock as the other changes of
///     a copy, so it never deletes a copy while a claim or a completion works on it.
/// </remarks>
public interface IPullRequestViewCopyStore
{
    /// <summary>
    ///     Returns a part of the copy when it is current, and otherwise gives the caller the lease to read the provider, or
    ///     reports that another reader holds the lease. Creates the copy when it does not exist. A part whose content
    ///     cannot be decrypted counts as stale when the caller asks for the content.
    /// </summary>
    /// <param name="key">The copy.</param>
    /// <param name="part">The part.</param>
    /// <param name="staleBefore">A part read before this time is no longer current.</param>
    /// <param name="withContent">Whether to decrypt and return the content of a current part.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestViewCopyClaim> ClaimAsync(
        PullRequestViewCopyKey key,
        PullRequestViewCopyPart part,
        DateTimeOffset staleBefore,
        bool withContent,
        CancellationToken ct);

    /// <summary>
    ///     Stores a part that the holder of the lease read, updates the summary of the copy and releases the lease. A part
    ///     above the size limits keeps its read time and summary without content.
    /// </summary>
    /// <remarks>
    ///     A write with a revision that differs from the revision of the copy makes the revision of the copy current and
    ///     deletes the file lists and diffs of every other revision. When a part other than the overview finds the new
    ///     revision, the store also deletes the overview, because it shows the earlier revision. The diffs of a file list
    ///     are stored with the file list, under its revision and comparison.
    /// </remarks>
    /// <param name="key">The copy.</param>
    /// <param name="leaseOwner">The lease the caller holds.</param>
    /// <param name="part">The part.</param>
    /// <param name="write">The content of the part and the summary it gives.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False when the caller no longer holds the lease, in which case nothing is stored.</returns>
    Task<bool> CompleteAsync(
        PullRequestViewCopyKey key,
        Guid leaseOwner,
        PullRequestViewCopyPart part,
        PullRequestViewCopyWrite write,
        CancellationToken ct);

    /// <summary>Releases the lease of the copy without storing anything, after a failed provider read.</summary>
    /// <param name="key">The copy.</param>
    /// <param name="leaseOwner">The lease the caller holds.</param>
    /// <param name="ct">Cancellation token.</param>
    Task ReleaseAsync(PullRequestViewCopyKey key, Guid leaseOwner, CancellationToken ct);

    /// <summary>Returns the summary of the copy without counting a view, or null when there is no copy.</summary>
    /// <param name="key">The copy.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestViewCopySummary?> ReadSummaryAsync(PullRequestViewCopyKey key, CancellationToken ct);

    /// <summary>
    ///     Marks every part of the copy as no longer current, unless the copy was last forced at or after
    ///     <paramref name="notBefore" />. Creates the copy when it does not exist.
    /// </summary>
    /// <param name="key">The copy.</param>
    /// <param name="notBefore">The earliest time of an earlier forced refresh that still allows this one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The time of the forced refresh, or null when the copy was forced too recently.</returns>
    Task<DateTimeOffset?> ForceAsync(PullRequestViewCopyKey key, DateTimeOffset notBefore, CancellationToken ct);

    /// <summary>
    ///     Deletes one stored part of the copy after ProPR changed it at the provider, so the next request reads the part
    ///     again, and ends the lease of the copy, so a read that began before the change stores nothing. The other parts
    ///     and the summary stay. Unlike <see cref="ForceAsync" />, the call has no rate limit.
    /// </summary>
    /// <param name="key">The copy.</param>
    /// <param name="part">The part to read again.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MarkStaleAsync(PullRequestViewCopyKey key, PullRequestViewCopyPart part, CancellationToken ct);

    /// <summary>Counts a view of the copy, when the copy exists.</summary>
    /// <param name="key">The copy.</param>
    /// <param name="ct">Cancellation token.</param>
    Task TouchAsync(PullRequestViewCopyKey key, CancellationToken ct);

    /// <summary>
    ///     Deletes the copies that nobody viewed since <paramref name="idleBefore" /> and the copies of inactive
    ///     connections, with their parts.
    /// </summary>
    /// <param name="idleBefore">
    ///     A copy whose stored view time lies before this time is deleted; see
    ///     <see cref="PullRequestViewCopyOptions.IdleBefore" />.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted copies.</returns>
    Task<int> PurgeAsync(DateTimeOffset idleBefore, CancellationToken ct);
}

/// <summary>The parts of a copy.</summary>
public static class PullRequestViewCopyParts
{
    /// <summary>The overview: title, description, state, branches, revision and linked items.</summary>
    public const string Overview = "overview";

    /// <summary>The conversation: threads, general comments, review summaries and activity.</summary>
    public const string Threads = "threads";

    /// <summary>The list of changed files of one revision.</summary>
    public const string Files = "files";

    /// <summary>The diff of one file in one revision.</summary>
    public const string Diff = "diff";

    /// <summary>The iterations or commits of the pull request at one revision.</summary>
    public const string Revisions = "revisions";

    /// <summary>
    ///     The readiness: the reviewers and their votes, whether the provider can merge the pull request and what blocks
    ///     it, and the merge options of the repository.
    /// </summary>
    public const string Readiness = "readiness";

    /// <summary>The commits of the pull request at one revision.</summary>
    public const string Commits = "commits";

    /// <summary>The list of the files that one commit of the pull request changes, at one revision of the pull request.</summary>
    public const string CommitFiles = "commit-files";

    /// <summary>The diff of one file that one commit of the pull request changes, at one revision of the pull request.</summary>
    public const string CommitDiff = "commit-diff";

    /// <summary>
    ///     The parts that belong to one revision of the pull request, so that a new revision deletes them: the file lists, the
    ///     diffs, the revision list, the commit list and the files and diffs of the commits.
    /// </summary>
    public static readonly IReadOnlyList<string> OfRevision = [Files, Diff, Revisions, Commits, CommitFiles, CommitDiff];

    /// <summary>Whether a part holds the diff of one file, which the size limit of a diff applies to.</summary>
    /// <param name="kind">One of the parts.</param>
    public static bool IsDiff(string kind) => kind is Diff or CommitDiff;

    /// <summary>
    ///     The part under which the diffs of a file list are stored: the diff of the pull request for a file list, and the
    ///     diff of a commit for the files of a commit.
    /// </summary>
    /// <param name="kind">The part of the file list.</param>
    public static string DiffOf(string kind) => kind == CommitFiles ? CommitDiff : Diff;
}

/// <summary>
///     A part of a copy. The overview, the conversation and the readiness exist once per copy. A file list exists per revision and
///     comparison, a diff per revision, comparison and file, and the revision list and the commit list per revision. The
///     files of a commit exist per revision and commit, and the diff of a file of a commit per revision, commit and file.
/// </summary>
/// <param name="Kind">One of <see cref="PullRequestViewCopyParts" />.</param>
/// <param name="RevisionKey">
///     For a file list, a diff or the revision list, the <see cref="PullRequestViewRevision.Key" /> of its revision; empty
///     otherwise.
/// </param>
/// <param name="CompareTo">
///     For a file list or a diff against an earlier revision, the head commit of that revision; for the files and the diffs
///     of a commit, the commit in lower case; empty for every change of the pull request and for the other parts.
/// </param>
/// <param name="FilePath">For a diff of the pull request or of a commit, the path of the file; empty otherwise.</param>
public sealed record PullRequestViewCopyPart(string Kind, string RevisionKey = "", string CompareTo = "", string FilePath = "")
{
    /// <summary>The overview of the copy.</summary>
    public static PullRequestViewCopyPart Overview { get; } = new(PullRequestViewCopyParts.Overview);

    /// <summary>The conversation of the copy.</summary>
    public static PullRequestViewCopyPart Threads { get; } = new(PullRequestViewCopyParts.Threads);

    /// <summary>The readiness of the copy.</summary>
    public static PullRequestViewCopyPart Readiness { get; } = new(PullRequestViewCopyParts.Readiness);

    /// <summary>The file list of a revision, against an earlier revision when <paramref name="compareTo" /> is given.</summary>
    public static PullRequestViewCopyPart Files(string revisionKey, string? compareTo) =>
        new(PullRequestViewCopyParts.Files, revisionKey, compareTo ?? string.Empty);

    /// <summary>The diff of one file in a revision, against an earlier revision when <paramref name="compareTo" /> is given.</summary>
    public static PullRequestViewCopyPart Diff(string revisionKey, string? compareTo, string filePath) =>
        new(PullRequestViewCopyParts.Diff, revisionKey, compareTo ?? string.Empty, filePath);

    /// <summary>The iterations or commits of the pull request at a revision.</summary>
    public static PullRequestViewCopyPart Revisions(string revisionKey) => new(PullRequestViewCopyParts.Revisions, revisionKey);

    /// <summary>The commits of the pull request at a revision.</summary>
    public static PullRequestViewCopyPart Commits(string revisionKey) => new(PullRequestViewCopyParts.Commits, revisionKey);

    /// <summary>The files that a commit of the pull request changes, at a revision of the pull request.</summary>
    public static PullRequestViewCopyPart CommitFiles(string revisionKey, string commit) =>
        new(PullRequestViewCopyParts.CommitFiles, revisionKey, commit.ToLowerInvariant());

    /// <summary>The diff of one file that a commit of the pull request changes, at a revision of the pull request.</summary>
    public static PullRequestViewCopyPart CommitDiff(string revisionKey, string commit, string filePath) =>
        new(PullRequestViewCopyParts.CommitDiff, revisionKey, commit.ToLowerInvariant(), filePath);
}

/// <summary>The copy of one pull request for one client and one source control connection.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ConnectionId">The source control connection whose credentials read the content.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="HostKey">The host without case and without a trailing slash.</param>
/// <param name="RepositoryKey">The repository identifier without case.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record PullRequestViewCopyKey(
    Guid ClientId,
    Guid ConnectionId,
    ScmProvider Provider,
    string HostKey,
    string RepositoryKey,
    int Number)
{
    /// <summary>The copy of a pull request for a client and a connection.</summary>
    public static PullRequestViewCopyKey For(Guid clientId, Guid connectionId, PullRequestIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new PullRequestViewCopyKey(clientId, connectionId, identity.Provider, identity.HostKey, identity.RepositoryKey, identity.Number);
    }
}

/// <summary>The summary of a conversation, which the state endpoint returns without content.</summary>
/// <param name="ThreadCount">The number of threads, general comments, review summaries and activity entries.</param>
/// <param name="CommentCount">The number of comments in all of them.</param>
/// <param name="NewestActivityAt">The newest publication, edit or change time, or null for an empty conversation.</param>
/// <param name="Stamp">A hash of the conversation that changes whenever the conversation changes.</param>
public sealed record PullRequestViewThreadSummary(int ThreadCount, int CommentCount, DateTimeOffset? NewestActivityAt, string Stamp);

/// <summary>The summary of a copy, stored next to its encrypted parts so that it can be read without decryption.</summary>
/// <param name="Revision">The revision that the newest overview read found.</param>
/// <param name="OverviewReadAt">When the newest stored overview read began.</param>
/// <param name="ThreadsReadAt">When the newest stored conversation read began.</param>
/// <param name="Threads">The summary of the conversation, or null before the first read.</param>
/// <param name="OverviewStamp">A hash of the newest stored overview, or null before the first read.</param>
public sealed record PullRequestViewCopySummary(
    PullRequestViewRevision Revision,
    DateTimeOffset? OverviewReadAt,
    DateTimeOffset? ThreadsReadAt,
    PullRequestViewThreadSummary? Threads,
    string? OverviewStamp = null)
{
    /// <summary>A copy without any read.</summary>
    public static PullRequestViewCopySummary Empty { get; } = new(PullRequestViewRevision.None, null, null, null);
}

/// <summary>The outcome of a claim on a part of a copy.</summary>
public enum PullRequestViewCopyClaimOutcome
{
    /// <summary>The part is current.</summary>
    Current = 0,

    /// <summary>The part is not current, and the caller holds the lease to read the provider.</summary>
    Leased = 1,

    /// <summary>The part is not current, and another reader holds the lease.</summary>
    Busy = 2,
}

/// <summary>The answer to a claim on a part of a copy.</summary>
/// <param name="Outcome">Whether the part is current, leased to the caller or leased to another reader.</param>
/// <param name="LeaseOwner">The lease of the caller, when the outcome is <see cref="PullRequestViewCopyClaimOutcome.Leased" />.</param>
/// <param name="Content">
///     The decrypted content of a current part, when the caller asked for it and the part was within the size limits.
/// </param>
/// <param name="ContentStored">Whether the current part holds content; false for a part above the size limits.</param>
/// <param name="ReadAt">When the stored read of the part began, or null when the copy has no such part.</param>
/// <param name="Summary">The summary of the copy.</param>
public sealed record PullRequestViewCopyClaim(
    PullRequestViewCopyClaimOutcome Outcome,
    Guid? LeaseOwner,
    string? Content,
    bool ContentStored,
    DateTimeOffset? ReadAt,
    PullRequestViewCopySummary Summary);

/// <summary>A part to store in a copy.</summary>
/// <param name="Content">The content in plain text; the store encrypts it.</param>
/// <param name="Revision">For the overview and a file list, the revision the read found.</param>
/// <param name="Threads">For the conversation, its summary.</param>
/// <param name="OverviewStamp">For the overview, a hash of its content.</param>
/// <param name="Diffs">
///     For a file list, the diffs that the listing of the provider held. The store keeps each as a diff part of the
///     revision and comparison of the file list, within the size limits. The diffs of the files of a commit become diff
///     parts of the commit.
/// </param>
public sealed record PullRequestViewCopyWrite(
    string Content,
    PullRequestViewRevision? Revision = null,
    PullRequestViewThreadSummary? Threads = null,
    string? OverviewStamp = null,
    IReadOnlyList<PullRequestViewCopyDiff>? Diffs = null);

/// <summary>The diff of one file that a file list stores with it.</summary>
/// <param name="FilePath">The path of the file.</param>
/// <param name="Content">The content of the diff part in plain text; the store encrypts it.</param>
public sealed record PullRequestViewCopyDiff(string FilePath, string Content);
