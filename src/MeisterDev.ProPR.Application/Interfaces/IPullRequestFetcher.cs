// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>
///     Interface for fetching pull request details and changed files from the source control provider.
/// </summary>
public interface IPullRequestFetcher
{
    /// <summary>
    ///     Fetches only the branch names and status of a pull request in a single lightweight call.
    ///     Use this to obtain the branch names needed for local workspace preparation before the
    ///     full content fetch.
    /// </summary>
    Task<PullRequestRef> FetchRefAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Fetches pull request details and changed files from the source control provider.
    /// </summary>
    /// <param name="organizationUrl">The URL of the organization.</param>
    /// <param name="projectId">The ID of the project.</param>
    /// <param name="repositoryId">The ID of the repository.</param>
    /// <param name="pullRequestId">The ID of the pull request.</param>
    /// <param name="iterationId">The ID of the iteration.</param>
    /// <param name="compareToIterationId">
    ///     When provided, only files changed between this iteration and
    ///     <paramref name="iterationId" /> are returned in <c>ChangedFiles</c>.
    ///     The full PR file list is still available via <c>PullRequest.AllPrFileSummaries</c>.
    ///     Pass <c>null</c> for a first-pass review where all changed files should be reviewed.
    /// </param>
    /// <param name="clientId">Optional client ID for credential retrieval.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <param name="compareToReviewRevision">
    ///     Optional provider-neutral review revision used by adapters that compute delta files from revisions.
    ///     Pass <c>null</c> to fetch the full current pull request scope.
    /// </param>
    /// <param name="workspace">
    ///     When provided, file content is read from the local git workspace instead of downloading
    ///     it from the remote SCM API. Pass <c>null</c> to use the remote API (default behaviour).
    /// </param>
    /// <param name="additionalFilePaths">
    ///     Paths of files that the review covers in addition to the delta. On a delta fetch, every file of the
    ///     full pull request listing whose path is in this set is fetched with its content and added to
    ///     <c>ChangedFiles</c>, like a file of the delta. A path that is not part of the pull request at the
    ///     fetched revision adds nothing. A full fetch contains every file of the pull request and ignores the
    ///     set. Pass <c>null</c> to fetch the delta alone.
    /// </param>
    /// <returns>A task that represents the asynchronous operation, containing the fetched pull request.</returns>
    Task<PullRequest> FetchAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        int? compareToIterationId = null,
        Guid? clientId = null,
        CancellationToken cancellationToken = default,
        ReviewRevision? compareToReviewRevision = null,
        IReviewRepositoryWorkspace? workspace = null,
        IReadOnlyCollection<string>? additionalFilePaths = null);

    /// <summary>
    ///     Fetches the diff for a single file within a pull request, avoiding the cost of a full PR fetch.
    ///     Returns <c>null</c> when the file is not part of the pull request's changed files.
    /// </summary>
    /// <param name="organizationUrl">The URL of the organization.</param>
    /// <param name="projectId">The ID of the project.</param>
    /// <param name="repositoryId">The ID of the repository.</param>
    /// <param name="pullRequestId">The ID of the pull request.</param>
    /// <param name="iterationId">The ID of the iteration.</param>
    /// <param name="filePath">The repository-relative path of the file to fetch.</param>
    /// <param name="compareToIterationId">
    ///     When provided, the file is resolved against the delta between this iteration and
    ///     <paramref name="iterationId" />.
    /// </param>
    /// <param name="clientId">Optional client ID for credential retrieval.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task that represents the asynchronous operation, containing the changed file or <c>null</c>.</returns>
    Task<ChangedFile?> FetchFileDiffAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        string filePath,
        int? compareToIterationId = null,
        Guid? clientId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Fetches only the pull request's comment threads, without downloading changed-file content.
    ///     Used by the passive thread-retention observer so it does not pull whole pull-request contents on
    ///     every crawl cycle. Provider adapters can use a thread-only request or fall back to a full fetch.
    /// </summary>
    /// <param name="organizationUrl">The URL of the organization.</param>
    /// <param name="projectId">The ID of the project.</param>
    /// <param name="repositoryId">The ID of the repository.</param>
    /// <param name="pullRequestId">The ID of the pull request.</param>
    /// <param name="clientId">Optional client ID for credential retrieval.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task that represents the asynchronous operation, containing the pull request's comment threads.</returns>
    Task<IReadOnlyList<PrCommentThread>> FetchThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Fetches the comments in the pull request's own conversation, which belong to no review thread.
    /// </summary>
    /// <remarks>
    ///     Asked for separately from the thread set, because the review prompt, the file reviewer and the
    ///     thread pass all read that set and none of them wants comments sitting on no file. Only mention
    ///     scanning asks for these, since a question addressed to the reviewer is as likely to be asked in the
    ///     conversation as on a line of code. Empty for the providers whose thread set already holds them.
    /// </remarks>
    /// <param name="organizationUrl">Provider scope path.</param>
    /// <param name="projectId">Provider project key.</param>
    /// <param name="repositoryId">Provider-native repository identifier.</param>
    /// <param name="pullRequestId">The pull request number.</param>
    /// <param name="clientId">Optional client ID for credential retrieval.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    Task<IReadOnlyList<PrCommentThread>> FetchConversationThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<PrCommentThread>>([]);
    }

    /// <summary>
    ///     Fetches what is needed to reason about a pull request's conversation: its metadata, its status, the
    ///     identity the connection authenticated as, and its comment threads. <c>ChangedFiles</c> comes back
    ///     empty, because none of the file content is downloaded; a caller that needs one file's diff asks for
    ///     it with <see cref="FetchFileDiffAsync" />.
    /// </summary>
    /// <remarks>
    ///     The thread pass runs on every revision of every assigned open pull request, so pulling the content
    ///     of every changed file to decide whether there is a thread to answer is the request profile behind a
    ///     large-pull-request overload. A failed thread read is reported by throwing, never by returning an
    ///     empty list: "no threads" and "could not read the threads" lead to opposite decisions about whether
    ///     the pull request has been dealt with.
    /// </remarks>
    /// <param name="organizationUrl">The URL of the organization.</param>
    /// <param name="projectId">The ID of the project.</param>
    /// <param name="repositoryId">The ID of the repository.</param>
    /// <param name="pullRequestId">The ID of the pull request.</param>
    /// <param name="iterationId">The iteration the caller is reasoning about.</param>
    /// <param name="clientId">Optional client ID for credential retrieval.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <param name="includeChangedFileManifest">
    ///     When <c>true</c>, <c>AllChangedFileSummaries</c> is populated with the path and change type of
    ///     every file the pull request changed. This is names only and downloads no content, but it costs one
    ///     more provider call, so a caller that only reads the conversation leaves it off. A caller that has
    ///     to distinguish a change that was never made from one it was not supplied with enables it.
    /// </param>
    /// <returns>The pull request with its threads and no changed-file content.</returns>
    Task<PullRequest> FetchThreadContextAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default,
        bool includeChangedFileManifest = false);
}
