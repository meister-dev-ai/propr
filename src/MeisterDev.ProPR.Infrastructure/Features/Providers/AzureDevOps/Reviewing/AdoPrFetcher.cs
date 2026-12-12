// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.Extensions.Logging;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

public sealed partial class AdoPrFetcher(
    VssConnectionFactory connectionFactory,
    IClientScmConnectionRepository connectionRepository,
    ILogger<AdoPrFetcher> logger) : IPullRequestFetcher, IProviderPullRequestFetcher
{
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    internal Func<string, CancellationToken, Task<GitHttpClient>>? GitClientResolver { get; set; }

    public async Task<IReadOnlyList<PrCommentThread>> FetchFeedbackThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid clientId,
        CancellationToken cancellationToken = default)
    {
        // Passive thread-retention path: fetch only the pull request's comment threads in one API call and
        // never download changed-file content. This runs once per crawl cycle when thread retention is on, so
        // it must not pull the whole pull request the way the review-grade FetchAsync does.
        var gitClient = await this.ResolveThreadClientAsync(organizationUrl, clientId, cancellationToken);
        return await this.LoadThreadsAsync(gitClient, projectId, repositoryId, pullRequestId, cancellationToken, true);
    }

    public async Task<PullRequestRef> FetchRefAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        var credentials = await AdoProviderAdapterHelpers.ResolveCredentialsAsync(
            connectionRepository,
            clientId,
            organizationUrl,
            cancellationToken);
        var connection = await connectionFactory.GetConnectionAsync(organizationUrl, credentials, cancellationToken);
        var gitClient = await connection.GetClientAsync<GitHttpClient>(cancellationToken);

        var pr = await gitClient.GetPullRequestAsync(
            projectId,
            repositoryId,
            pullRequestId,
            cancellationToken: cancellationToken);

        var status = pr.Status switch
        {
            PullRequestStatus.Abandoned => PrStatus.Abandoned,
            PullRequestStatus.Completed => PrStatus.Completed,
            _ => PrStatus.Active,
        };

        return new PullRequestRef(pr.SourceRefName ?? "", pr.TargetRefName ?? "", status);
    }

    public async Task<PullRequest> FetchAsync(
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
        IReadOnlyCollection<string>? additionalFilePaths = null)
    {
        var (gitClient, authorizedIdentityId) = await this.ResolveReviewClientAsync(organizationUrl, clientId, cancellationToken);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, organizationUrl);

        // Get PR metadata
        var pr = await gitClient.GetPullRequestAsync(
            projectId,
            repositoryId,
            pullRequestId,
            cancellationToken: cancellationToken);

        // Get iteration for source/base commit SHAs
        var iteration = await gitClient.GetPullRequestIterationAsync(
            projectId,
            repositoryId,
            pullRequestId,
            iterationId,
            cancellationToken: cancellationToken);

        var sourceCommit = iteration.SourceRefCommit?.CommitId
                           ?? pr.LastMergeSourceCommit?.CommitId ?? "";

        var baseCommit = iteration.CommonRefCommit?.CommitId
                         ?? pr.LastMergeTargetCommit?.CommitId ?? "";

        // On a re-review pass, fetch only the delta (files changed since the last reviewed
        // iteration) with full content.  Also fetch the full cumulative manifest (no content)
        // so the AI still has the complete PR scope for context.
        var deltaChanges = await AdoPullRequestIterationChangePager.LoadAllAsync(
            (top, skip, ct) => gitClient.GetPullRequestIterationChangesAsync(
                projectId,
                repositoryId,
                pullRequestId,
                iterationId,
                top,
                skip,
                compareToIterationId,
                cancellationToken: ct),
            cancellationToken);

        // Build the full PR manifest (paths + change types only, no content download) when
        // we're doing a delta review.  On a first-pass fetch compareTo is null and the two
        // lists are identical, so we skip the extra API call. The files the review covers in
        // addition to the delta are taken from this listing, because the iteration comparison
        // does not contain a file that did not change since the compared iteration.
        IReadOnlyList<GitPullRequestChange>? allChanges = null;
        if (compareToIterationId.HasValue)
        {
            allChanges = await AdoPullRequestIterationChangePager.LoadAllAsync(
                (top, skip, ct) => gitClient.GetPullRequestIterationChangesAsync(
                    projectId,
                    repositoryId,
                    pullRequestId,
                    iterationId,
                    top,
                    skip,
                    cancellationToken: ct),
                cancellationToken);
        }

        var reviewedChanges = allChanges is null
            ? deltaChanges
            : DeltaFileAdditions.AddRequestedFiles(deltaChanges, allChanges, additionalFilePaths, GetChangedFilePath);

        var changedFiles = new List<ChangedFile>();
        foreach (var change in reviewedChanges)
        {
            var changedFile = await this.CreateChangedFileFromChangeAsync(
                gitClient,
                projectId,
                repositoryId,
                sourceCommit,
                baseCommit,
                change,
                cancellationToken,
                workspace);

            if (changedFile != null)
            {
                changedFiles.Add(changedFile);
            }
        }

        var allChangedFileSummaries = allChanges?
            .Select(CreateSummaryFromChange)
            .OfType<ChangedFileSummary>()
            .ToList()
            .AsReadOnly();

        var existingThreads = await this.FetchExistingThreadsAsync(
            gitClient,
            projectId,
            repositoryId,
            pullRequestId,
            cancellationToken);

        return new PullRequest(
            organizationUrl,
            projectId,
            repositoryId,
            pr.Repository?.Name ?? repositoryId,
            pullRequestId,
            iterationId,
            pr.Title ?? "",
            pr.Description,
            pr.SourceRefName ?? "",
            pr.TargetRefName ?? "",
            changedFiles.AsReadOnly(),
            ExistingThreads: existingThreads,
            AllChangedFileSummaries: allChangedFileSummaries,
            AuthorizedIdentityId: authorizedIdentityId,
            Author: ToPullRequestAuthor(host, pr.CreatedBy))
        {
            FetchedHeadSha = workspace is null || workspace.Lease?.HeadSha == sourceCommit ? sourceCommit : null,
        };
    }

    public async Task<ChangedFile?> FetchFileDiffAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        string filePath,
        int? compareToIterationId = null,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        var credentials = await AdoProviderAdapterHelpers.ResolveCredentialsAsync(
            connectionRepository,
            clientId,
            organizationUrl,
            cancellationToken);
        var connection = await connectionFactory.GetConnectionAsync(organizationUrl, credentials, cancellationToken);
        await connection.ConnectAsync(cancellationToken);
        var gitClient = await connection.GetClientAsync<GitHttpClient>(cancellationToken);

        var pr = await gitClient.GetPullRequestAsync(
            projectId,
            repositoryId,
            pullRequestId,
            cancellationToken: cancellationToken);

        var iteration = await gitClient.GetPullRequestIterationAsync(
            projectId,
            repositoryId,
            pullRequestId,
            iterationId,
            cancellationToken: cancellationToken);

        var sourceCommit = iteration.SourceRefCommit?.CommitId
                           ?? pr.LastMergeSourceCommit?.CommitId ?? "";

        var baseCommit = iteration.CommonRefCommit?.CommitId
                         ?? pr.LastMergeTargetCommit?.CommitId ?? "";

        // Read from the ADO item API with the leading slash it expects, but emit a repo-relative path.
        var apiPath = ToAdoApiPath(filePath);
        var repoRelativePath = ToRepoRelativePath(filePath);
        var isBinary = BinaryFileDetector.IsBinary(repoRelativePath);

        if (isBinary)
        {
            return new ChangedFile(repoRelativePath, ChangeType.Edit, string.Empty, string.Empty, true);
        }

        var headContent = sourceCommit.Length >= 6
            ? (await this.TryResolveHeadContentAsync(gitClient, projectId, repositoryId, apiPath, sourceCommit, cancellationToken)).Content
            : string.Empty;

        var baseContent = baseCommit.Length >= 6
            ? (await this.TryResolveBaseContentAsync(gitClient, projectId, repositoryId, apiPath, baseCommit, cancellationToken)).Content
            : string.Empty;

        if (string.IsNullOrEmpty(headContent) && string.IsNullOrEmpty(baseContent))
        {
            return null;
        }

        var fallbackChangeType = string.IsNullOrEmpty(headContent) ? ChangeType.Delete : ChangeType.Edit;
        var changeType = string.IsNullOrEmpty(baseContent) ? ChangeType.Add : fallbackChangeType;

        var diff = BuildUnifiedDiff(baseContent, headContent, repoRelativePath);

        return new ChangedFile(repoRelativePath, changeType, headContent, diff);
    }

    public async Task<PullRequest> FetchThreadContextAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default,
        bool includeChangedFileManifest = false)
    {
        // Two API calls: the pull request itself and its threads. No file content, because whether a
        // reviewer thread needs answering is determined from the conversation alone. A pass that then
        // requires one file's diff requests that one file. The changed-file names cost a third call and are
        // retrieved only when the caller requests them.
        var credentials = await AdoProviderAdapterHelpers.ResolveCredentialsAsync(
            connectionRepository,
            clientId,
            organizationUrl,
            cancellationToken);
        var connection = await connectionFactory.GetConnectionAsync(organizationUrl, credentials, cancellationToken);
        await connection.ConnectAsync(cancellationToken);
        var authorizedIdentityId = connection.AuthorizedIdentity?.Id;
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, organizationUrl);
        var gitClient = await connection.GetClientAsync<GitHttpClient>(cancellationToken);

        var pr = await gitClient.GetPullRequestAsync(
            projectId,
            repositoryId,
            pullRequestId,
            cancellationToken: cancellationToken);

        var threads = await this.LoadThreadsAsync(
            gitClient,
            projectId,
            repositoryId,
            pullRequestId,
            cancellationToken);

        IReadOnlyList<ChangedFileSummary>? changedFileManifest = null;
        if (includeChangedFileManifest)
        {
            var changes = await AdoPullRequestIterationChangePager.LoadAllAsync(
                (top, skip, ct) => gitClient.GetPullRequestIterationChangesAsync(
                    projectId,
                    repositoryId,
                    pullRequestId,
                    iterationId,
                    top,
                    skip,
                    cancellationToken: ct),
                cancellationToken);

            changedFileManifest = changes
                .Select(CreateSummaryFromChange)
                .OfType<ChangedFileSummary>()
                .ToList()
                .AsReadOnly();
        }

        return new PullRequest(
            organizationUrl,
            projectId,
            repositoryId,
            pr.Repository?.Name ?? repositoryId,
            pullRequestId,
            iterationId,
            pr.Title ?? "",
            pr.Description,
            pr.SourceRefName ?? "",
            pr.TargetRefName ?? "",
            [],
            pr.Status switch
            {
                PullRequestStatus.Abandoned => PrStatus.Abandoned,
                PullRequestStatus.Completed => PrStatus.Completed,
                _ => PrStatus.Active,
            },
            threads,
            changedFileManifest,
            authorizedIdentityId,
            Author: ToPullRequestAuthor(host, pr.CreatedBy));
    }

    public async Task<IReadOnlyList<PrCommentThread>> FetchThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        // Passive thread-retention path: fetch only the pull request's comment threads in one API call and
        // never download changed-file content. This runs once per crawl cycle when thread retention is on, so
        // it must not pull the whole pull request the way the review-grade FetchAsync does.
        var gitClient = await this.ResolveThreadClientAsync(organizationUrl, clientId, cancellationToken);

        return await this.FetchExistingThreadsAsync(gitClient, projectId, repositoryId, pullRequestId, cancellationToken);
    }

    // A test that replaces the thread client replaces the client of the review fetch as well. The authorized
    // identity is then unknown.
    private async Task<(GitHttpClient Client, Guid? AuthorizedIdentityId)> ResolveReviewClientAsync(
        string organizationUrl,
        Guid? clientId,
        CancellationToken ct)
    {
        if (this.GitClientResolver is not null)
        {
            return (await this.GitClientResolver(organizationUrl, ct), null);
        }

        var credentials = await AdoProviderAdapterHelpers.ResolveCredentialsAsync(connectionRepository, clientId, organizationUrl, ct);
        var connection = await connectionFactory.GetConnectionAsync(organizationUrl, credentials, ct);
        await connection.ConnectAsync(ct);
        return (await connection.GetClientAsync<GitHttpClient>(ct), connection.AuthorizedIdentity?.Id);
    }

    private async Task<GitHttpClient> ResolveThreadClientAsync(string organizationUrl, Guid? clientId, CancellationToken ct)
    {
        if (this.GitClientResolver is not null)
        {
            return await this.GitClientResolver(organizationUrl, ct);
        }

        var credentials = await AdoProviderAdapterHelpers.ResolveCredentialsAsync(connectionRepository, clientId, organizationUrl, ct);
        var connection = await connectionFactory.GetConnectionAsync(organizationUrl, credentials, ct);
        await connection.ConnectAsync(ct);
        return await connection.GetClientAsync<GitHttpClient>(ct);
    }

    // Azure DevOps returns repo-root-absolute item paths (with a leading slash); the rest of the pipeline
    // and the other provider adapters use repo-relative paths without it. Paths that leave this adapter as
    // ChangedFile/ChangedFileSummary are normalized to the repo-relative form so downstream path matching
    // (comment anchoring, changed-line scope, retention diff keys) is provider-neutral.
    internal static string ToRepoRelativePath(string path)
    {
        return string.IsNullOrEmpty(path) ? path : path.Replace('\\', '/').TrimStart('/');
    }

    // The inverse: the Azure DevOps item APIs expect the leading slash, so a repo-relative path handed
    // back to the ADO client is given it.
    private static string ToAdoApiPath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        return normalized.StartsWith('/') ? normalized : "/" + normalized;
    }

    // The host is derived from the organization URL the same way every other Azure DevOps host-scoped id in
    // this adapter family is derived, which normalizes to the host authority: all organizations on one host
    // share the key space. Azure DevOps identity ids are GUIDs, so that is safe. The payload states nothing
    // about an identity being a bot, so the signal stays absent rather than being guessed from the name.
    internal static PullRequestAuthor? ToPullRequestAuthor(ProviderHostRef host, IdentityRef? createdBy)
    {
        if (string.IsNullOrWhiteSpace(createdBy?.Id))
        {
            return null;
        }

        var login = string.IsNullOrWhiteSpace(createdBy.UniqueName) ? createdBy.DisplayName : createdBy.UniqueName;

        return new PullRequestAuthor(host, createdBy.Id, login, createdBy.DisplayName);
    }

    // The repository-relative path a change contributes to the fetched files, or null for a folder.
    private static string? GetChangedFilePath(GitPullRequestChange change)
    {
        return change.Item?.IsFolder == true || string.IsNullOrEmpty(change.Item?.Path)
            ? null
            : ToRepoRelativePath(change.Item.Path);
    }

    internal static ChangedFileSummary? CreateSummaryFromChange(GitChange change)
    {
        if (change.Item?.IsFolder == true || string.IsNullOrEmpty(change.Item?.Path))
        {
            return null;
        }

        var changeType = change.ChangeType switch
        {
            VersionControlChangeType.Add => ChangeType.Add,
            VersionControlChangeType.Delete => ChangeType.Delete,
            _ when change.ChangeType.HasFlag(VersionControlChangeType.Rename) => ChangeType.Rename,
            _ => ChangeType.Edit,
        };

        return new ChangedFileSummary(ToRepoRelativePath(change.Item.Path), changeType);
    }

    /// <summary>
    ///     Creates a change file representation from a GitPullRequestChange, including fetching file contents and generating
    ///     diffs as needed.
    /// </summary>
    private async Task<ChangedFile?> CreateChangedFileFromChangeAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        string sourceCommit,
        string baseCommit,
        GitPullRequestChange change,
        CancellationToken cancellationToken,
        IReviewRepositoryWorkspace? workspace = null)
    {
        if (change.Item?.IsFolder == true)
        {
            return null;
        }

        var path = change.Item?.Path ?? "";
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var changeType = MapAdoChangeType(change);
        var originalPath = ExtractOriginalPathForRename(change, changeType);
        var renameWithMissingSource = changeType == ChangeType.Rename && originalPath is null;
        var isBinary = BinaryFileDetector.IsBinary(path);

        var (headContent, baseContent, diff, contentUnchanged) = await this.ReadChangeContentAsync(
            gitClient,
            projectId,
            repositoryId,
            path,
            sourceCommit,
            baseCommit,
            changeType,
            originalPath,
            renameWithMissingSource,
            isBinary,
            workspace,
            cancellationToken);

        var repoRelativePath = ToRepoRelativePath(path);
        var resolvedDiff = isBinary ? "" : diff ?? BuildUnifiedDiff(baseContent, headContent, repoRelativePath);

        return new ChangedFile(
            repoRelativePath,
            changeType,
            headContent,
            resolvedDiff,
            isBinary,
            originalPath is null ? null : ToRepoRelativePath(originalPath),
            contentUnchanged);
    }

    private static ChangeType MapAdoChangeType(GitPullRequestChange change)
    {
        return change.ChangeType switch
        {
            VersionControlChangeType.Add => ChangeType.Add,
            VersionControlChangeType.Edit => ChangeType.Edit,
            VersionControlChangeType.Delete => ChangeType.Delete,
            _ when change.ChangeType.HasFlag(VersionControlChangeType.Rename) => ChangeType.Rename,
            _ => ChangeType.Edit,
        };
    }

    // For renames/moves, the original path is stored in SourceServerItem.
    // We must fetch base content at that path on the base commit; the new path didn't exist there.
    // SourceServerItem may be null when ADO does not populate it (e.g. cross-tree moves); skip the
    // base fetch in that case rather than using the new path which would produce a spurious 404.
    private static string? ExtractOriginalPathForRename(GitPullRequestChange change, ChangeType changeType)
    {
        return changeType == ChangeType.Rename ? change.SourceServerItem : null;
    }

    private async Task<(string HeadContent, string BaseContent, string? Diff, bool ContentUnchanged)> ReadChangeContentAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        string path,
        string sourceCommit,
        string baseCommit,
        ChangeType changeType,
        string? originalPath,
        bool renameWithMissingSource,
        bool isBinary,
        IReviewRepositoryWorkspace? workspace,
        CancellationToken cancellationToken)
    {
        if (isBinary)
        {
            return (string.Empty, string.Empty, null, false);
        }

        return workspace is not null
            ? await this.ReadChangeContentFromWorkspaceAsync(workspace, path, changeType, originalPath, renameWithMissingSource, cancellationToken)
            : await this.ReadChangeContentFromRemoteAsync(
                gitClient,
                projectId,
                repositoryId,
                path,
                sourceCommit,
                baseCommit,
                changeType,
                originalPath,
                renameWithMissingSource,
                cancellationToken);
    }

    private async Task<(string HeadContent, string BaseContent, string? Diff, bool ContentUnchanged)> ReadChangeContentFromWorkspaceAsync(
        IReviewRepositoryWorkspace workspace,
        string path,
        ChangeType changeType,
        string? originalPath,
        bool renameWithMissingSource,
        CancellationToken cancellationToken)
    {
        var headContent = string.Empty;
        var baseContent = string.Empty;

        // Read content directly from the local git workspace — avoids N GetItemAsync calls
        if (changeType != ChangeType.Delete)
        {
            headContent = await workspace.ReadFileAsync(path, "source", cancellationToken) ?? string.Empty;
        }

        if (changeType != ChangeType.Add && !renameWithMissingSource)
        {
            var basePathToRead = originalPath ?? path;
            baseContent = await workspace.ReadFileAsync(basePathToRead, "target", cancellationToken) ?? string.Empty;
        }

        // The workspace compares the blob of the original path in the merge-base revision with the blob of the new
        // path in the head revision. When they are the same blob, the rename changed no line, and the diff is empty.
        // Otherwise the workspace receives the original path with the new one, so the diff of a renamed file
        // contains the lines the pull request changed and not the whole file as added.
        if (changeType == ChangeType.Rename
            && originalPath is not null
            && await workspace.IsUnchangedMoveAsync(originalPath, path, cancellationToken))
        {
            return (headContent, baseContent, string.Empty, true);
        }

        var diff = await workspace.GetUnifiedDiffAsync(
            path,
            changeType == ChangeType.Rename ? originalPath : null,
            cancellationToken);
        return (headContent, baseContent, diff, false);
    }

    private async Task<(string HeadContent, string BaseContent, string? Diff, bool ContentUnchanged)> ReadChangeContentFromRemoteAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        string path,
        string sourceCommit,
        string baseCommit,
        ChangeType changeType,
        string? originalPath,
        bool renameWithMissingSource,
        CancellationToken cancellationToken)
    {
        var head = new AdoItemRead(string.Empty, null);
        var @base = new AdoItemRead(string.Empty, null);

        if (changeType != ChangeType.Delete && sourceCommit.Length >= 6)
        {
            head = await this.TryResolveHeadContentAsync(
                gitClient,
                projectId,
                repositoryId,
                path,
                sourceCommit,
                cancellationToken);
        }

        if (changeType == ChangeType.Add || renameWithMissingSource)
        {
            if (renameWithMissingSource)
            {
                logger.LogInformation(
                    "Skipping base content fetch for renamed file {Path}: SourceServerItem is not available",
                    path);
            }
        }
        else if (baseCommit.Length >= 6)
        {
            var basePathToFetch = originalPath ?? path;
            @base = await this.TryResolveBaseContentAsync(
                gitClient,
                projectId,
                repositoryId,
                basePathToFetch,
                baseCommit,
                cancellationToken);
        }
        else
        {
            logger.LogInformation(
                "Skipping base content fetch for {Path}: base commit SHA is absent or malformed",
                path);
        }

        // Azure DevOps returns the blob id with each item. A rename whose two items have the same blob id changed
        // no content. A failed read has no blob id, so it never counts as unchanged.
        var contentUnchanged = changeType == ChangeType.Rename
                               && originalPath is not null
                               && !string.IsNullOrWhiteSpace(head.ObjectId)
                               && string.Equals(head.ObjectId, @base.ObjectId, StringComparison.OrdinalIgnoreCase);
        return (head.Content, @base.Content, null, contentUnchanged);
    }

    /// <summary>
    ///     Tries to fetch the base content of a change, with the blob id of the item. A failed fetch returns empty
    ///     content and no blob id.
    /// </summary>
    private async Task<AdoItemRead> TryResolveBaseContentAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        string path,
        string baseCommit,
        CancellationToken cancellationToken)
    {
        try
        {
            var item = await gitClient.GetItemAsync(
                projectId,
                repositoryId,
                path,
                null, // scopePath
                null, // recursionLevel
                null, // includeContentMetadata
                null, // latestProcessedChange
                null, // download
                new GitVersionDescriptor
                {
                    VersionType = GitVersionType.Commit,
                    Version = baseCommit,
                },
                true, // includeContent
                null, // resolveLfs
                null, // sanitize
                null, // userState
                cancellationToken);
            return new AdoItemRead(item.Content ?? "", item.ObjectId);
        }
        catch (Exception ex)
        {
            LogBaseContentFetchWarning(logger, path, baseCommit, ex);
            return new AdoItemRead(string.Empty, null);
        }
    }

    /// <summary>
    ///     Tries to fetch the head content of a change, with the blob id of the item. A failed fetch returns empty
    ///     content and no blob id.
    /// </summary>
    private async Task<AdoItemRead> TryResolveHeadContentAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        string path,
        string sourceCommit,
        CancellationToken cancellationToken)
    {
        try
        {
            var item = await gitClient.GetItemAsync(
                projectId,
                repositoryId,
                path,
                null, // scopePath
                null, // recursionLevel
                null, // includeContentMetadata
                null, // latestProcessedChange
                null, // download
                new GitVersionDescriptor
                {
                    VersionType = GitVersionType.Commit,
                    Version = sourceCommit,
                },
                true, // includeContent
                null, // resolveLfs
                null, // sanitize
                null, // userState
                cancellationToken);
            return new AdoItemRead(item.Content ?? "", item.ObjectId);
        }
        catch (Exception ex)
        {
            LogHeadContentFetchWarning(logger, path, sourceCommit, ex);
            return new AdoItemRead(string.Empty, null);
        }
    }

    private static string BuildUnifiedDiff(string oldContent, string newContent, string filePath)
    {
        return UnifiedDiffBuilder.Build(oldContent, newContent, filePath);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Failed to fetch head content for {Path} at commit {Commit}")]
    private static partial void LogHeadContentFetchWarning(ILogger logger, string path, string commit, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Failed to fetch base content for {Path} at commit {Commit}")]
    private static partial void LogBaseContentFetchWarning(ILogger logger, string path, string commit, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Failed to fetch existing comment threads for PR #{PullRequestId}. Proceeding without thread context.")]
    private static partial void LogThreadFetchWarning(ILogger logger, int pullRequestId, Exception ex);

    // The review path treats an unreadable thread list as no thread context and carries on with the file
    // review, which is a deliberate degradation. The thread pass cannot: for it, "no threads" means the
    // pull request has been dealt with. The two callers therefore differ in whether the failure is swallowed,
    // and never in how the threads are read.
    private async Task<IReadOnlyList<PrCommentThread>> FetchExistingThreadsAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        int pullRequestId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await this.LoadThreadsAsync(gitClient, projectId, repositoryId, pullRequestId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogThreadFetchWarning(logger, pullRequestId, ex);
            return [];
        }
    }

    private async Task<IReadOnlyList<PrCommentThread>> LoadThreadsAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        int pullRequestId,
        CancellationToken cancellationToken, bool strict = false)
    {
        var rawThreads = await gitClient.GetThreadsAsync(
            projectId,
            repositoryId,
            pullRequestId,
            cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (strict && rawThreads is null)
        {
            throw new CodeInsightIncompleteEnumerationException();
        }

        return (rawThreads ?? [])
            .Where(t => !t.IsDeleted && t.Comments?.Count > 0)
            .Select(t => new PrCommentThread(
                t.Id.ToString(CultureInfo.InvariantCulture),
                t.ThreadContext?.FilePath,
                t.ThreadContext?.RightFileStart?.Line,
                t.Comments!
                    .Where(c => !c.IsDeleted)
                    .Select(ToThreadComment)
                    .ToList()
                    .AsReadOnly(),
                t.Status.ToString()))
            .ToList()
            .AsReadOnly();
    }

    internal static PrThreadComment ToThreadComment(Comment comment)
    {
        return new PrThreadComment(
            comment.Author?.DisplayName ?? "Unknown",
            comment.Content ?? "",
            Guid.TryParse(comment.Author?.Id, out var authorId) ? authorId : null,
            comment.Id,
            comment.PublishedDate != default
                ? new DateTimeOffset(comment.PublishedDate, TimeSpan.Zero)
                : null,
            // Azure DevOps returns its own activity entries ("added a reviewer", a vote, a policy
            // result) through this same API, authored by a system identity and typed as System.
            comment.CommentType == CommentType.System,
            // The VSS identity GUID as the payload spells it. It is the same identifier the pull-request
            // payload carries for its author, so one account is one identifier across the two reads. Carried
            // as text rather than as the parsed GUID above, so an identifier this adapter cannot parse still
            // names the account.
            NormalizeOptional(comment.Author?.Id));
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>The content of one item read from Azure DevOps, and its blob id.</summary>
    /// <param name="Content">The content, or an empty string when the read failed.</param>
    /// <param name="ObjectId">The blob id of the item, or null when the read failed or returned none.</param>
    private sealed record AdoItemRead(string Content, string? ObjectId);
}
