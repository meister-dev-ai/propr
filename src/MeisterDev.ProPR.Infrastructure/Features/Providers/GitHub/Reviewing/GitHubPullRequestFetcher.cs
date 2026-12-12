// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

internal sealed class GitHubPullRequestFetcher(
    GitHubConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IProviderPullRequestFetcher
{
    // The thread connection is read across pages: pageInfo carries whether another page exists and the cursor
    // to resume from. The comment connection inside each thread is still read to one page, so a thread past a
    // hundred comments contributes its first hundred. That is a separate query keyed on the thread rather than
    // a deeper nesting of this one, and rare enough to be worth keeping apart from the common case.
    private const string ReviewThreadsQuery =
        "query ReviewThreads($owner: String!, $name: String!, $pullRequestNumber: Int!, $after: String) { repository(owner: $owner, name: $name) { pullRequest(number: $pullRequestNumber) { reviewThreads(first: 100, after: $after) { pageInfo { hasNextPage endCursor } nodes { id isResolved path line comments(first: 100) { pageInfo { hasNextPage endCursor } nodes { databaseId body createdAt author { login ... on User { databaseId } ... on Bot { databaseId } } } } } } } } }";

    public ScmProvider Provider => ScmProvider.GitHub;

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
        if (!clientId.HasValue)
        {
            throw new InvalidOperationException("GitHub pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.GitHub, organizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId.Value, host, cancellationToken);
        var repositoryPath = await this.ResolveRepositoryPathAsync(context, host, repositoryId, cancellationToken);
        var pullRequest = await this.GetPullRequestAsync(
            context,
            host,
            repositoryPath,
            pullRequestId,
            cancellationToken);
        var changedFilesResponse = await this.GetChangedFilesAsync(
            context,
            host,
            repositoryPath,
            pullRequestId,
            cancellationToken);
        var isDeltaReview = compareToIterationId.HasValue || compareToReviewRevision is not null;
        var deltaChangedFilesResponse = await this.TryGetDeltaFilesAsync(
                                            context,
                                            host,
                                            repositoryPath,
                                            pullRequest,
                                            changedFilesResponse,
                                            compareToReviewRevision,
                                            cancellationToken)
                                        ?? changedFilesResponse;
        var reviewedFilesResponse = DeltaFileAdditions.AddRequestedFiles(
            deltaChangedFilesResponse,
            changedFilesResponse,
            additionalFilePaths,
            file => NormalizePath(file.FileName));
        var changedFiles = await this.BuildChangedFilesAsync(
            context,
            host,
            repositoryPath,
            pullRequest,
            reviewedFilesResponse,
            cancellationToken);
        var allChangedFileSummaries = changedFilesResponse
            .Select(change => new ChangedFileSummary(change.FileName, MapChangeType(change.Status)))
            .ToList()
            .AsReadOnly();
        var existingThreads = await this.FetchExistingThreadsAsync(
            context,
            host,
            repositoryPath,
            pullRequestId,
            cancellationToken);

        return new PullRequest(
            organizationUrl,
            projectId,
            repositoryId,
            repositoryPath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? repositoryId,
            pullRequestId,
            iterationId,
            pullRequest.Title ?? $"Pull Request #{pullRequestId}",
            pullRequest.Body,
            pullRequest.Head?.Ref ?? string.Empty,
            pullRequest.Base?.Ref ?? string.Empty,
            changedFiles.AsReadOnly(),
            MapStatus(pullRequest),
            existingThreads,
            isDeltaReview ? allChangedFileSummaries : null,
            AuthorizedIdentityName: context.AuthenticatedActorLogin,
            Author: ToPullRequestAuthor(host, pullRequest))
        {
            FetchedHeadSha = pullRequest.Head?.Sha,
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
        if (!clientId.HasValue)
        {
            throw new InvalidOperationException("GitHub pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.GitHub, organizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId.Value, host, cancellationToken);
        var repositoryPath = await this.ResolveRepositoryPathAsync(context, host, repositoryId, cancellationToken);
        var pullRequest = await this.GetPullRequestAsync(
            context,
            host,
            repositoryPath,
            pullRequestId,
            cancellationToken);

        var headSha = pullRequest.Head?.Sha ?? string.Empty;
        var baseSha = pullRequest.Base?.Sha ?? string.Empty;
        var path = NormalizePath(filePath) ?? filePath;
        var isBinary = BinaryFileDetector.IsBinary(path);

        if (isBinary)
        {
            return new ChangedFile(path, ChangeType.Edit, string.Empty, string.Empty, true);
        }

        var headContent = await this.TryReadFileAsync(context, host, repositoryPath, path, headSha, cancellationToken);
        var baseContent = await this.TryReadFileAsync(context, host, repositoryPath, path, baseSha, cancellationToken);

        if (headContent is null && baseContent is null)
        {
            return null;
        }

        ChangeType changeType;
        if (baseContent is null)
        {
            changeType = ChangeType.Add;
        }
        else if (headContent is null)
        {
            changeType = ChangeType.Delete;
        }
        else
        {
            changeType = ChangeType.Edit;
        }

        var diff = UnifiedDiffBuilder.Build(baseContent ?? string.Empty, headContent ?? string.Empty, path);

        return new ChangedFile(path, changeType, headContent ?? string.Empty, diff);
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
        // Metadata and threads only: whether a reviewer thread needs answering is determined from the
        // conversation, so every content download is omitted. A caller that requires one file's diff requests
        // that one file. The changed-file names are queried only when the caller requests them.
        if (!clientId.HasValue)
        {
            throw new InvalidOperationException("GitHub pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.GitHub, organizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId.Value, host, cancellationToken);
        var repositoryPath = await this.ResolveRepositoryPathAsync(context, host, repositoryId, cancellationToken);
        var pullRequest = await this.GetPullRequestAsync(
            context,
            host,
            repositoryPath,
            pullRequestId,
            cancellationToken);
        var existingThreads = await this.FetchExistingThreadsAsync(
            context,
            host,
            repositoryPath,
            pullRequestId,
            cancellationToken);

        IReadOnlyList<ChangedFileSummary>? changedFileManifest = null;
        if (includeChangedFileManifest)
        {
            var files = await this.GetChangedFilesAsync(
                context,
                host,
                repositoryPath,
                pullRequestId,
                cancellationToken);

            changedFileManifest = files
                .Select(file => new ChangedFileSummary(file.FileName, MapChangeType(file.Status)))
                .ToList()
                .AsReadOnly();
        }

        return new PullRequest(
            organizationUrl,
            projectId,
            repositoryId,
            repositoryPath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? repositoryId,
            pullRequestId,
            iterationId,
            pullRequest.Title ?? $"Pull Request #{pullRequestId}",
            pullRequest.Body,
            pullRequest.Head?.Ref ?? string.Empty,
            pullRequest.Base?.Ref ?? string.Empty,
            [],
            MapStatus(pullRequest),
            existingThreads,
            changedFileManifest,
            AuthorizedIdentityName: context.AuthenticatedActorLogin,
            Author: ToPullRequestAuthor(host, pullRequest))
        {
            FetchedHeadSha = pullRequest.Head?.Sha,
        };
    }

    public async Task<IReadOnlyList<PrCommentThread>> FetchThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        // Threads-only path for the passive thread-retention observer: run just the review-threads query,
        // never the full pull-request fetch with changed-file content, so it stays cheap on every crawl cycle.
        if (!clientId.HasValue)
        {
            throw new InvalidOperationException("GitHub pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.GitHub, organizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId.Value, host, cancellationToken);
        var repositoryPath = await this.ResolveRepositoryPathAsync(context, host, repositoryId, cancellationToken);
        return await this.FetchExistingThreadsAsync(context, host, repositoryPath, pullRequestId, cancellationToken);
    }

    public async Task<IReadOnlyList<PrCommentThread>> FetchFeedbackThreadsAsync(
        string organizationUrl, string projectId, string repositoryId, int pullRequestId, Guid clientId, CancellationToken ct = default)
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, organizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId, host, ct);
        var repositoryPath = await this.ResolveRepositoryPathAsync(context, host, repositoryId, ct);
        return await this.FetchExistingThreadsAsync(context, host, repositoryPath, pullRequestId, ct, true);
    }

    /// <summary>
    ///     Reads the pull request's own conversation. GitHub keeps those comments on the issue timeline, not
    ///     in the review-thread connection the rest of this adapter reads, so a question asked there is
    ///     invisible without this. Each comment is its own conversation, because GitHub threads nothing here.
    /// </summary>
    public async Task<IReadOnlyList<PrCommentThread>> FetchConversationThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        if (!clientId.HasValue)
        {
            throw new InvalidOperationException("GitHub pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.GitHub, organizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId.Value, host, cancellationToken);
        var repositoryPath = await this.ResolveRepositoryPathAsync(context, host, repositoryId, cancellationToken);

        var comments = await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.GetConversationCommentPageAsync(
                context,
                host,
                repositoryPath,
                pullRequestId,
                page,
                pageSize,
                pageCt),
            comment => comment.Id.ToString(CultureInfo.InvariantCulture),
            $"GitHub's conversation listing for pull request {pullRequestId}",
            cancellationToken);

        return comments
            .Select(comment => new PrCommentThread(
                comment.Id.ToString(CultureInfo.InvariantCulture),

                // No file and no line: this comment sits on the pull request, not on the diff. That absence
                // is what tells the reply publisher to answer with a quote rather than into a thread.
                null,
                null,
                [
                    new PrThreadComment(
                        comment.User?.Login ?? "Unknown",
                        comment.Body ?? string.Empty,
                        null,
                        comment.Id,
                        comment.CreatedAt,
                        false,

                        // Mention scanning reads this listing as well as the review threads, so a question
                        // asked on the pull request itself names its author the same way one asked on a line
                        // of code does.
                        comment.User?.Id is > 0 and { } userId
                            ? userId.ToString(CultureInfo.InvariantCulture)
                            : null),
                ],
                "Active"))
            .ToList()
            .AsReadOnly();
    }

    private async Task<IReadOnlyList<GitHubPullRequestFileResponse>?> TryGetDeltaFilesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        GitHubPullRequestResponse pullRequest,
        IReadOnlyList<GitHubPullRequestFileResponse> allFiles,
        ReviewRevision? compareToReviewRevision,
        CancellationToken ct)
    {
        if (compareToReviewRevision is null)
        {
            return allFiles;
        }

        var currentHeadSha = NormalizeRevision(pullRequest.Head?.Sha);
        var baselineHeadSha = NormalizeRevision(compareToReviewRevision.HeadSha);
        if (string.IsNullOrWhiteSpace(currentHeadSha) || string.IsNullOrWhiteSpace(baselineHeadSha))
        {
            return null;
        }

        if (string.Equals(currentHeadSha, baselineHeadSha, StringComparison.Ordinal))
        {
            return [];
        }

        var compareFiles = await this.TryGetComparedFilesAsync(
            context,
            host,
            repositoryPath,
            baselineHeadSha,
            currentHeadSha,
            ct);
        if (compareFiles is null)
        {
            return null;
        }

        if (compareFiles.Count == 0)
        {
            return [];
        }

        var deltaPaths = BuildDeltaPathSet(compareFiles);
        var filteredFiles = allFiles
            .Where(file => IsDeltaFile(file, deltaPaths))
            .ToList();

        return filteredFiles.Count == compareFiles.Count
            ? filteredFiles.AsReadOnly()
            : null;
    }

    private async Task<ProviderRestPager.RestPage<GitHubIssueCommentResponse>> GetConversationCommentPageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
            GitHubConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/issues/{pullRequestId.ToString(CultureInfo.InvariantCulture)}/comments",
                BuildPageQuery(page, pageSize)),
            ct: ct);
        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub conversation lookup failed with status {(int)response.StatusCode}.");
        }

        var comments = await response.Content.ReadFromJsonAsync<IReadOnlyList<GitHubIssueCommentResponse>>(ct) ?? [];
        return new ProviderRestPager.RestPage<GitHubIssueCommentResponse>(
            comments,
            GitHubPaginationHeaders.ReadGitHubHasMore(response));
    }

    private async Task<string> ResolveRepositoryPathAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryId,
        CancellationToken ct)
    {
        if (LooksLikeRepositoryPath(repositoryId))
        {
            return NormalizeRepositoryPath(repositoryId);
        }

        using var request = await context.CreateAuthenticatedRequestAsync(
            GitHubConnectionVerifier.BuildApiUri(host, $"/repositories/{Uri.EscapeDataString(repositoryId)}"),
            ct: ct);
        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub repository lookup failed with status {(int)response.StatusCode}.");
        }

        var repository = await response.Content.ReadFromJsonAsync<GitHubRepositoryResponse>(ct)
                         ?? throw new InvalidOperationException("GitHub repository lookup returned an empty payload.");
        if (string.IsNullOrWhiteSpace(repository.FullName))
        {
            throw new InvalidOperationException("GitHub repository lookup did not return a repository full name.");
        }

        return repository.FullName.Trim();
    }

    private static bool LooksLikeRepositoryPath(string repositoryId)
    {
        return !string.IsNullOrWhiteSpace(repositoryId)
               && repositoryId.Contains('/', StringComparison.Ordinal)
               && repositoryId.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 2;
    }

    private static string NormalizeRepositoryPath(string repositoryId)
    {
        return string.Join(
            '/',
            repositoryId.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private async Task<GitHubPullRequestResponse> GetPullRequestAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
            GitHubConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/pulls/{pullRequestId}"),
            ct: ct);
        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub pull-request lookup failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<GitHubPullRequestResponse>(ct)
               ?? throw new InvalidOperationException("GitHub pull-request lookup returned an empty payload.");
    }

    private async Task<IReadOnlyList<GitHubPullRequestFileResponse>> GetChangedFilesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        CancellationToken ct)
    {
        return await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.GetChangedFilePageAsync(
                context,
                host,
                $"/repos/{repositoryPath}/pulls/{pullRequestId}/files",
                page,
                pageSize,
                pageCt),
            file => file.FileName,
            $"GitHub's changed-file listing for pull request {pullRequestId}",
            ct);
    }

    private async Task<ProviderRestPager.RestPage<GitHubPullRequestFileResponse>> GetChangedFilePageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string path,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
            GitHubConnectionVerifier.BuildApiUri(host, path, BuildPageQuery(page, pageSize)),
            ct: ct);
        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub changed-file lookup failed with status {(int)response.StatusCode}.");
        }

        var files = await response.Content.ReadFromJsonAsync<IReadOnlyList<GitHubPullRequestFileResponse>>(ct)
                    ?? [];

        return new ProviderRestPager.RestPage<GitHubPullRequestFileResponse>(
            files,
            GitHubPaginationHeaders.ReadGitHubHasMore(response));
    }

    private async Task<IReadOnlyList<GitHubPullRequestFileResponse>?> TryGetComparedFilesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        string baseRevision,
        string headRevision,
        CancellationToken ct)
    {
        // A comparison that cannot be read in full answers null, which sends the caller back to reviewing every
        // changed file. That is the one incomplete read worth absorbing: it widens the review rather than
        // narrowing it. It also covers the case where this endpoint does not paginate its file list at all, in
        // which case a second page repeats the first and the read is abandoned for the full set.
        return await ProviderRestPager.TryLoadAllAsync(
            (page, pageSize, pageCt) => this.GetComparedFilePageAsync(
                context,
                host,
                repositoryPath,
                baseRevision,
                headRevision,
                page,
                pageSize,
                pageCt),
            file => file.FileName,
            $"GitHub's comparison of {baseRevision} and {headRevision}",
            ct);
    }

    private async Task<ProviderRestPager.RestPage<GitHubPullRequestFileResponse>> GetComparedFilePageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        string baseRevision,
        string headRevision,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
            GitHubConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/compare/{Uri.EscapeDataString(baseRevision)}...{Uri.EscapeDataString(headRevision)}",
                BuildPageQuery(page, pageSize)),
            ct: ct);
        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub comparison lookup failed with status {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<GitHubCompareResponse>(ct);

        return new ProviderRestPager.RestPage<GitHubPullRequestFileResponse>(
            payload?.Files ?? [],
            GitHubPaginationHeaders.ReadGitHubHasMore(response));
    }

    // The first page asks for a size and no page number, which is the request a single-page collection made
    // before it was read across pages: GitHub serves page one either way, and a collection that fits in one
    // page still costs exactly one request.
    private static string BuildPageQuery(int page, int pageSize)
    {
        var size = $"per_page={pageSize.ToString(CultureInfo.InvariantCulture)}";

        return page <= 1 ? size : $"{size}&page={page.ToString(CultureInfo.InvariantCulture)}";
    }

    private async Task<List<ChangedFile>> BuildChangedFilesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        GitHubPullRequestResponse pullRequest,
        IReadOnlyList<GitHubPullRequestFileResponse> files,
        CancellationToken ct)
    {
        var changedFiles = new List<ChangedFile>(files.Count);
        var headSha = pullRequest.Head?.Sha ?? string.Empty;
        var baseSha = pullRequest.Base?.Sha ?? string.Empty;

        foreach (var file in files)
        {
            var changedFile = await this.BuildChangedFileAsync(context, host, repositoryPath, file, headSha, baseSha, ct);
            if (changedFile is not null)
            {
                changedFiles.Add(changedFile);
            }
        }

        return changedFiles;
    }

    private async Task<ChangedFile?> BuildChangedFileAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        GitHubPullRequestFileResponse file,
        string headSha,
        string baseSha,
        CancellationToken ct)
    {
        var path = NormalizePath(file.FileName);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var changeType = MapChangeType(file.Status);
        var originalPath = changeType == ChangeType.Rename ? NormalizePath(file.PreviousFileName) : null;
        var isBinary = BinaryFileDetector.IsBinary(path);

        string? headRead = null;
        string? baseRead = null;
        if (!isBinary)
        {
            if (changeType != ChangeType.Delete)
            {
                headRead = await this.TryReadFileAsync(context, host, repositoryPath, path, headSha, ct);
            }

            if (changeType != ChangeType.Add)
            {
                var basePath = originalPath ?? path;
                baseRead = await this.TryReadFileAsync(context, host, repositoryPath, basePath, baseSha, ct);
            }
        }

        var headContent = headRead ?? string.Empty;
        var baseContent = baseRead ?? string.Empty;

        string diff;
        if (isBinary)
        {
            diff = string.Empty;
        }
        else if (string.IsNullOrWhiteSpace(file.Patch))
        {
            diff = UnifiedDiffBuilder.Build(baseContent, headContent, path);
        }
        else
        {
            diff = file.Patch!;
        }

        // GitHub counts the added and deleted lines of each file against the merge base. A rename counts as
        // unchanged content when GitHub reports no added and no deleted line and both contents were read and are
        // equal. A read that found nothing never counts.
        var contentUnchanged = changeType == ChangeType.Rename
                               && originalPath is not null
                               && file.Additions == 0
                               && file.Deletions == 0
                               && headRead is not null
                               && baseRead is not null
                               && string.Equals(headRead, baseRead, StringComparison.Ordinal);

        return new ChangedFile(path, changeType, headContent, diff, isBinary, originalPath, contentUnchanged);
    }

    private async Task<string?> TryReadFileAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        string path,
        string revision,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
            GitHubConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/contents/{Uri.EscapeDataString(path)}",
                $"ref={Uri.EscapeDataString(revision)}"),
            ct: ct);
        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub file lookup failed with status {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<GitHubContentResponse>(ct)
                      ?? throw new InvalidOperationException("GitHub file lookup returned an empty payload.");
        if (string.Equals(payload.Encoding, "base64", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(payload.Content))
        {
            var raw = payload.Content.Replace("\n", string.Empty, StringComparison.Ordinal);
            return Encoding.UTF8.GetString(Convert.FromBase64String(raw));
        }

        return payload.Content;
    }

    private async Task<IReadOnlyList<PrCommentThread>> FetchExistingThreadsAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        CancellationToken ct, bool requireComplete = false)
    {
        var parts = repositoryPath.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            throw new InvalidOperationException("GitHub repository path must be in owner/name format.");
        }

        var threads = await ProviderCursorPager.LoadAllAsync(
            (cursor, pageCt) => this.GetReviewThreadPageAsync(
                context,
                host,
                parts[0],
                parts[1],
                pullRequestId,
                cursor,
                pageCt, requireComplete),
            $"GitHub's review-thread listing for pull request {pullRequestId}",
            ct);

        return threads
            .Where(thread => thread.Comments.Nodes.Count > 0)
            .Select(thread => new PrCommentThread(
                thread.Id,
                NormalizePath(thread.Path),
                thread.Line,
                thread.Comments.Nodes.Select(ToThreadComment).ToList().AsReadOnly(),
                thread.IsResolved == true ? "Fixed" : "Active"))
            .ToList()
            .AsReadOnly();
    }

    private async Task<ProviderCursorPager.CursorPage<GitHubReviewThreadNode>> GetReviewThreadPageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string owner,
        string name,
        int pullRequestId,
        string? after,
        CancellationToken ct, bool requireComplete = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GitHubConnectionVerifier.BuildGraphQlUri(host))
        {
            Content = JsonContent.Create(
                new
                {
                    query = ReviewThreadsQuery,
                    variables = new
                    {
                        owner,
                        name,
                        pullRequestNumber = pullRequestId,
                        after,
                    },
                }),
        };
        await context.AuthorizeRequestAsync(request, ct);

        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub thread lookup failed with status {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<GitHubGraphQlResponse>(ct)
                      ?? throw new InvalidOperationException("GitHub thread lookup returned an empty payload.");
        var connection = payload.Data?.Repository?.PullRequest?.ReviewThreads;
        if (requireComplete && payload.Errors is { Count: > 0 })
        {
            throw new InvalidOperationException("GitHub feedback lookup returned GraphQL errors.");
        }

        if (requireComplete && (connection?.Nodes is null || connection.PageInfo is null
                                                          || connection.Nodes.Any(thread =>
                                                              thread.IsResolved is null || string.IsNullOrWhiteSpace(thread.Id) ||
                                                              thread.Comments?.Nodes is null || thread.Comments.PageInfo is null
                                                              || thread.Comments.PageInfo.HasNextPage)))
        {
            throw new CodeInsightIncompleteEnumerationException();
        }

        return new ProviderCursorPager.CursorPage<GitHubReviewThreadNode>(
            connection?.Nodes ?? [],
            connection?.PageInfo?.HasNextPage ?? false,
            connection?.PageInfo?.EndCursor);
    }

    private static PrThreadComment ToThreadComment(GitHubReviewCommentNode comment)
    {
        var externalUserId = comment.Author?.Login ?? comment.Author?.DatabaseId?.ToString();
        Guid? stableAuthorId = string.IsNullOrWhiteSpace(externalUserId)
            ? null
            : StableGuidGenerator.Create(externalUserId);

        return new PrThreadComment(
            comment.Author?.Login ?? "Unknown",
            comment.Body ?? string.Empty,
            stableAuthorId,
            comment.DatabaseId ?? 0,
            comment.CreatedAt,
            // The account's numeric id, which the pull-request payload's "user.id" carries as well, so
            // one person is the same identifier whether they opened the pull request or commented on it. The
            // query asks for it on both the User and the Bot shape; an actor of neither shape leaves it absent.
            AuthorNativeId: comment.Author?.DatabaseId?.ToString(CultureInfo.InvariantCulture));
    }

    internal static ChangeType MapChangeType(string? status)
    {
        return status?.Trim().ToLowerInvariant() switch
        {
            "added" => ChangeType.Add,
            "removed" => ChangeType.Delete,
            "renamed" => ChangeType.Rename,
            _ => ChangeType.Edit,
        };
    }

    // "user" carries the author: "id" is the identifier, "login" the login. GitHub does not usually populate
    // "name" on this response, so the display name is often absent. GitHub names the account kind in "type",
    // and the bot signal is read from there. A payload without that field leaves the signal unset.
    private static PullRequestAuthor? ToPullRequestAuthor(ProviderHostRef host, GitHubPullRequestResponse pullRequest)
    {
        if (pullRequest.User?.Id is not { } userId)
        {
            return null;
        }

        var isBot = string.IsNullOrWhiteSpace(pullRequest.User.Type)
            ? (bool?)null
            : string.Equals(pullRequest.User.Type, "Bot", StringComparison.OrdinalIgnoreCase);

        return new PullRequestAuthor(
            host,
            userId.ToString(CultureInfo.InvariantCulture),
            pullRequest.User.Login,
            pullRequest.User.Name,
            isBot);
    }

    private static PrStatus MapStatus(GitHubPullRequestResponse pullRequest)
    {
        if (pullRequest.MergedAt is not null)
        {
            return PrStatus.Completed;
        }

        return string.Equals(pullRequest.State, "open", StringComparison.OrdinalIgnoreCase)
            ? PrStatus.Active
            : PrStatus.Abandoned;
    }

    private static string? NormalizePath(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? null : path.Trim().TrimStart('/');
    }

    private static string? NormalizeRevision(string? revision)
    {
        return string.IsNullOrWhiteSpace(revision) ? null : revision.Trim();
    }

    private static HashSet<string> BuildDeltaPathSet(IEnumerable<GitHubPullRequestFileResponse> files)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (NormalizePath(file.FileName) is { } filePath)
            {
                paths.Add(filePath);
            }

            if (NormalizePath(file.PreviousFileName) is { } previousPath)
            {
                paths.Add(previousPath);
            }
        }

        return paths;
    }

    private static bool IsDeltaFile(GitHubPullRequestFileResponse file, IReadOnlySet<string> deltaPaths)
    {
        return (NormalizePath(file.FileName) is { } filePath && deltaPaths.Contains(filePath))
               || (NormalizePath(file.PreviousFileName) is { } previousPath && deltaPaths.Contains(previousPath));
    }

    private sealed record GitHubRepositoryResponse(
        [property: JsonPropertyName("full_name")]
        string? FullName);

    private sealed record GitHubIssueCommentResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("user")] GitHubCommentUserResponse? User);

    private sealed record GitHubCommentUserResponse(
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("id")] long? Id);

    private sealed record GitHubPullRequestResponse(
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("merged_at")]
        DateTimeOffset? MergedAt,
        [property: JsonPropertyName("head")] GitHubRefResponse? Head,
        [property: JsonPropertyName("base")] GitHubRefResponse? Base,
        [property: JsonPropertyName("user")] GitHubPullRequestUserResponse? User);

    private sealed record GitHubPullRequestUserResponse(
        [property: JsonPropertyName("id")] long? Id,
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("type")] string? Type);

    private sealed record GitHubRefResponse(
        [property: JsonPropertyName("ref")] string? Ref,
        [property: JsonPropertyName("sha")] string? Sha);

    private sealed record GitHubPullRequestFileResponse(
        [property: JsonPropertyName("filename")]
        string FileName,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("previous_filename")]
        string? PreviousFileName,
        [property: JsonPropertyName("patch")] string? Patch,
        [property: JsonPropertyName("additions")]
        int? Additions = null,
        [property: JsonPropertyName("deletions")]
        int? Deletions = null);

    private sealed record GitHubCompareResponse([property: JsonPropertyName("files")] IReadOnlyList<GitHubPullRequestFileResponse>? Files);

    private sealed record GitHubContentResponse(
        [property: JsonPropertyName("content")]
        string? Content,
        [property: JsonPropertyName("encoding")]
        string? Encoding);

    private sealed record GitHubGraphQlResponse(
        [property: JsonPropertyName("data")] GitHubGraphQlData? Data,
        [property: JsonPropertyName("errors")] IReadOnlyList<JsonElement>? Errors = null);

    private sealed record GitHubGraphQlData(
        [property: JsonPropertyName("repository")]
        GitHubGraphQlRepository? Repository);

    private sealed record GitHubGraphQlRepository(
        [property: JsonPropertyName("pullRequest")]
        GitHubGraphQlPullRequest? PullRequest);

    private sealed record GitHubGraphQlPullRequest(
        [property: JsonPropertyName("reviewThreads")]
        GitHubReviewThreadsConnection? ReviewThreads);

    private sealed record GitHubReviewThreadsConnection(
        [property: JsonPropertyName("nodes")] IReadOnlyList<GitHubReviewThreadNode>? Nodes,
        [property: JsonPropertyName("pageInfo")]
        GitHubPageInfo? PageInfo);

    private sealed record GitHubPageInfo(
        [property: JsonPropertyName("hasNextPage")]
        bool HasNextPage,
        [property: JsonPropertyName("endCursor")]
        string? EndCursor);

    private sealed record GitHubReviewThreadNode(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("isResolved")]
        bool? IsResolved,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("line")] int? Line,
        [property: JsonPropertyName("comments")]
        GitHubReviewCommentsConnection Comments);

    private sealed record GitHubReviewCommentsConnection(
        [property: JsonPropertyName("nodes")] IReadOnlyList<GitHubReviewCommentNode> Nodes,
        [property: JsonPropertyName("pageInfo")]
        GitHubPageInfo? PageInfo = null);

    private sealed record GitHubReviewCommentNode(
        [property: JsonPropertyName("databaseId")]
        long? DatabaseId,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("createdAt")]
        DateTimeOffset CreatedAt,
        [property: JsonPropertyName("author")] GitHubActorNode? Author);

    private sealed record GitHubActorNode(
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("databaseId")]
        long? DatabaseId);
}
