// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Reads one pull request live for the PR view, with the credentials of one source control connection of a client.
///     Each provider family has one implementation.
/// </summary>
/// <remarks>
///     The reader takes the credentials of the connection named in the target and never resolves a connection by host,
///     because two connections of a client on the same host can reach different repositories. A read that the provider
///     refuses, that does not find the pull request or that fails throws <see cref="PullRequestViewReadException" />.
/// </remarks>
public interface IPullRequestViewReader
{
    /// <summary>The provider family this implementation serves.</summary>
    ScmProvider Provider { get; }

    /// <summary>
    ///     Reads the title, the description, the state, the author, the branches, the web address, the head and base
    ///     revision and the linked work items or issues of the pull request.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">The provider refused the read, did not find the pull request or failed.</exception>
    Task<PullRequestViewLiveOverview> ReadOverviewAsync(PullRequestViewTarget target, CancellationToken ct);

    /// <summary>
    ///     Reads the conversation of the pull request: the file threads, the general comments, the review summaries and,
    ///     where the provider returns them, the system events. ProPR's own comments are marked through the ownership
    ///     resolver, to which the reader contributes the account the connection authenticates as.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="ownership">The provenance of the comments ProPR posted on the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">The provider refused the read, did not find the pull request or failed.</exception>
    Task<PullRequestViewConversation> ReadConversationAsync(
        PullRequestViewTarget target,
        ThreadOwnershipResolver ownership,
        CancellationToken ct);

    /// <summary>
    ///     Reads the files that the pull request changes at its current revision, with the old path of a renamed file and,
    ///     where the provider lists them, the line counts. A provider whose listing holds a patch per file also returns the
    ///     diffs, so that one read fills the diffs of every file.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="compareTo">
    ///     An earlier head commit of the pull request: for Azure DevOps the head commit of an iteration, for the other
    ///     providers a commit of the pull request. The listing then holds the files that changed between that commit and
    ///     the current head. Null lists every change of the pull request.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">The provider refused the read, did not find the pull request or failed.</exception>
    Task<PullRequestViewChanges> ReadChangesAsync(PullRequestViewTarget target, string? compareTo, CancellationToken ct);

    /// <summary>
    ///     Reads the diff of one changed file at the given revision. The diff of a renamed file compares the old path at the
    ///     base with the new path at the head.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="revision">The revision whose file list contains the file.</param>
    /// <param name="file">The file as the file list of the revision gives it.</param>
    /// <param name="compareTo">The head commit of an earlier revision to compare with, as for <see cref="ReadChangesAsync" />.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">
    ///     The provider refused the read, did not find the pull request or failed, or the pull request no longer has the
    ///     given revision.
    /// </exception>
    Task<PullRequestViewFileDiff> ReadFileDiffAsync(
        PullRequestViewTarget target,
        PullRequestViewRevision revision,
        PullRequestViewChangedFile file,
        string? compareTo,
        CancellationToken ct);

    /// <summary>
    ///     Reads the revisions of the pull request, newest first: the iterations of an Azure DevOps pull request and the
    ///     commits of a GitHub, GitLab or Forgejo pull request, at most <see cref="PullRequestViewRevisions.MaxRevisions" />.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">The provider refused the read, did not find the pull request or failed.</exception>
    Task<PullRequestViewRevisions> ReadRevisionsAsync(PullRequestViewTarget target, CancellationToken ct);

    /// <summary>
    ///     Reads the commits of the pull request in the order of the provider, with their messages, authors and, where the
    ///     listing names them, their parents, at most <see cref="PullRequestViewCommits.MaxCommits" />.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">The provider refused the read, did not find the pull request or failed.</exception>
    Task<PullRequestViewCommits> ReadCommitsAsync(PullRequestViewTarget target, CancellationToken ct);

    /// <summary>
    ///     Reads the files that one commit of the pull request changes against its first parent. The revision of the answer
    ///     names the commit as head and its first parent as base. A provider whose listing holds a patch per file also
    ///     returns the diffs.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="commit">
    ///     The commit as the commit list of the pull request gives it. A commit without parents in the list has its parents
    ///     read from the provider.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">
    ///     The provider refused the read, did not find the commit or failed, or the commit has no parent to compare with.
    /// </exception>
    Task<PullRequestViewChanges> ReadCommitChangesAsync(PullRequestViewTarget target, PullRequestViewCommit commit, CancellationToken ct);

    /// <summary>
    ///     Reads the diff of one file that a commit changes against its first parent. The diff of a renamed file compares
    ///     the old path at the parent with the new path at the commit.
    /// </summary>
    /// <param name="target">The pull request and the connection to read it with.</param>
    /// <param name="commit">The revision that the changes of the commit name: the commit as head and its first parent as base.</param>
    /// <param name="file">The file as the changes of the commit give it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">The provider refused the read, did not find the commit or failed.</exception>
    Task<PullRequestViewFileDiff> ReadCommitFileDiffAsync(
        PullRequestViewTarget target,
        PullRequestViewRevision commit,
        PullRequestViewChangedFile file,
        CancellationToken ct);
}

/// <summary>A pull request and the source control connection of a client that the PR view reads it with.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ConnectionId">The source control connection of the client whose credentials the read uses.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="ProviderScopePath">
///     The scope coordinate of the pull request in the client: the organization address for Azure DevOps and the
///     address of the host for GitHub, GitLab and Forgejo.
/// </param>
/// <param name="ProviderProjectKey">The project coordinate of the pull request in the client.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record PullRequestViewTarget(
    Guid ClientId,
    Guid ConnectionId,
    ScmProvider Provider,
    string HostBaseUrl,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    int Number);

/// <summary>Why a live read of the PR view failed.</summary>
public enum PullRequestViewReadFailure
{
    /// <summary>The provider answered with an error, or the answer could not be read.</summary>
    Failed = 0,

    /// <summary>The provider does not know the pull request or the repository.</summary>
    NotFound = 1,

    /// <summary>The provider refused the credentials of the connection, or the connection is unavailable.</summary>
    Refused = 2,

    /// <summary>The provider limited the rate of requests.</summary>
    Throttled = 3,
}

/// <summary>A live read of the PR view failed.</summary>
/// <param name="failure">Why the read failed.</param>
/// <param name="message">A message without provider response text, credentials or content.</param>
/// <param name="innerException">The exception that caused the failure, if any.</param>
public sealed class PullRequestViewReadException(PullRequestViewReadFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    /// <summary>Why the read failed.</summary>
    public PullRequestViewReadFailure Failure { get; } = failure;
}
