// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Cryptography;
using System.Text;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Keeps the files that users marked as reviewed in the PR view, per user, client, pull request and file, with the head
///     commit at which the user marked each file and the diff version of the file at that time.
/// </summary>
public interface IPullRequestReviewMarkStore
{
    /// <summary>Reads the marks of one user on one pull request in one client.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<PullRequestReviewMark>> ReadAsync(Guid userId, Guid clientId, PullRequestIdentity identity, CancellationToken ct);

    /// <summary>
    ///     Marks the files in <paramref name="marked" /> at the head commit and removes the marks of the files in
    ///     <paramref name="unmarked" />, in one transaction. Marking a file again moves its mark to the new head commit and
    ///     the new diff version.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="headSha">The head commit of the revision at which the user marked the files, in lower case.</param>
    /// <param name="marked">
    ///     The paths of the files to mark, each with the diff version of the file at the head commit as
    ///     <see cref="PullRequestReviewMarks.DiffVersionOf" /> builds it, or null when the file list holds none.
    /// </param>
    /// <param name="unmarked">The paths of the files whose marks to remove.</param>
    /// <param name="now">The time of the marks.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     False when the user would hold more than <see cref="PullRequestReviewMarks.MaxMarksPerPullRequest" /> marks on the
    ///     pull request afterwards; the store then changes nothing.
    /// </returns>
    Task<bool> SetAsync(
        Guid userId,
        Guid clientId,
        PullRequestIdentity identity,
        string headSha,
        IReadOnlyDictionary<string, string?> marked,
        IReadOnlyCollection<string> unmarked,
        DateTimeOffset now,
        CancellationToken ct);

    /// <summary>
    ///     Deletes the marks of the pull requests that were merged or closed before <paramref name="before" />, and the marks
    ///     set before <paramref name="before" /> on pull requests that the index of the client does not list.
    /// </summary>
    /// <param name="before">The time before which a close or a mark counts as expired.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted marks.</returns>
    Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct);
}

/// <summary>A file that a user marked as reviewed.</summary>
/// <param name="FilePath">The path of the file at the head commit of the mark.</param>
/// <param name="HeadSha">The head commit of the revision at which the user marked the file, in lower case.</param>
/// <param name="MarkedAt">When the user marked the file.</param>
/// <param name="DiffVersion">
///     The diff version of the file at the head commit of the mark, as <see cref="PullRequestReviewMarks.DiffVersionOf" />
///     builds it, or null when the file list of that head held none.
/// </param>
public sealed record PullRequestReviewMark(string FilePath, string HeadSha, DateTimeOffset MarkedAt, string? DiffVersion = null);

/// <summary>The limits and periods of the reviewed marks.</summary>
public static class PullRequestReviewMarks
{
    /// <summary>
    ///     How long ProPR keeps the marks of a pull request after it was merged or closed, and a mark on a pull request that
    ///     the index of the client does not list.
    /// </summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>How often the purge worker deletes expired marks.</summary>
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    /// <summary>The number of files that one request may mark or unmark.</summary>
    public const int MaxFilesPerRequest = 3000;

    /// <summary>The number of marks that one user may hold on one pull request.</summary>
    public const int MaxMarksPerPullRequest = 10000;

    /// <summary>
    ///     The number of earlier head commits whose marks without a diff version ProPR checks against the current head in
    ///     one request, newest marks first. The marks at older head commits count as outdated without a provider read.
    /// </summary>
    public const int MaxComparedHeads = 10;

    /// <summary>
    ///     The diff version of a mark: a SHA-256 of the kind of change, the old path and the diff version of the file in
    ///     the file list, in lower-case hexadecimal. A mark keeps its file reviewed while the pull request changes the file
    ///     in the same way, also after a rebase or a force push.
    /// </summary>
    /// <param name="file">The file in the file list of the whole pull request.</param>
    /// <returns>The diff version, or null when the file list holds no diff version of the file.</returns>
    public static string? DiffVersionOf(PullRequestViewChangedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.DiffVersion is null
            ? null
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{file.ChangeType}\n{file.OriginalPath}\n{file.DiffVersion}")));
    }
}

/// <summary>Whether a reviewed mark still applies to the file at the current head.</summary>
public enum PullRequestReviewMarkStatus
{
    /// <summary>
    ///     The mark is at the current head, the pull request changes the file in the same way as at the head commit of the
    ///     mark, or, for a mark without a diff version, the file did not change between the two commits.
    /// </summary>
    Valid = 0,

    /// <summary>
    ///     The pull request changes the file differently since the head commit of the mark, or ProPR could not read the file
    ///     list or compare the two commits, for example while the provider is unavailable.
    /// </summary>
    Outdated = 1,
}

/// <summary>A reviewed mark with its status at the current head.</summary>
/// <param name="FilePath">The path of the file at the head commit of the mark.</param>
/// <param name="HeadSha">The head commit of the revision at which the user marked the file.</param>
/// <param name="MarkedAt">When the user marked the file.</param>
/// <param name="Status">Whether the mark applies to the file at the current head.</param>
public sealed record PullRequestReviewMarkState(string FilePath, string HeadSha, DateTimeOffset MarkedAt, PullRequestReviewMarkStatus Status);

/// <summary>The reviewed marks of the calling user on a pull request in one client.</summary>
/// <param name="Revision">The current revision of the pull request; <see cref="PullRequestViewRevision.None" /> when ProPR did not read it.</param>
/// <param name="LastMarkedHeadSha">
///     The head commit of the newest mark that is not at the current head, which the comparison "Since my last review"
///     uses, or null when every mark is at the current head or the user has no mark.
/// </param>
/// <param name="LiveFailure">Why ProPR could not read the current revision, the file list or a comparison, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, as the operator reads it, or null.</param>
/// <param name="Marks">The marks, ordered by path.</param>
public sealed record PullRequestReviewMarksContent(
    PullRequestViewRevision Revision,
    string? LastMarkedHeadSha,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    IReadOnlyList<PullRequestReviewMarkState> Marks);

/// <summary>The outcome of a change of the reviewed marks.</summary>
public enum PullRequestReviewMarksUpdate
{
    /// <summary>ProPR stored the change.</summary>
    Stored = 0,

    /// <summary>The client is not active or does not reach the pull request.</summary>
    NotReached = 1,

    /// <summary>The user would hold more than <see cref="PullRequestReviewMarks.MaxMarksPerPullRequest" /> marks on the pull request.</summary>
    TooManyMarks = 2,

    /// <summary>The head commit is neither the current head nor a revision in the revision list of the pull request.</summary>
    UnknownRevision = 3,

    /// <summary>ProPR could not read the current revision or the revision list of the pull request to check the head commit.</summary>
    RevisionUnreadable = 4,
}
