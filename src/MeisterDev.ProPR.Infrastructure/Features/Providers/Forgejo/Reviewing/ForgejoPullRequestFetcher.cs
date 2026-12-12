// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

internal sealed class ForgejoPullRequestFetcher(
    ForgejoConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IProviderPullRequestFetcher
{
    public ScmProvider Provider => ScmProvider.Forgejo;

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
            throw new InvalidOperationException("Forgejo pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.Forgejo, organizationUrl);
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
            AuthorizedIdentityName: context.AuthenticatedUsername,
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
            throw new InvalidOperationException("Forgejo pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.Forgejo, organizationUrl);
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

    public async Task<IReadOnlyList<PrCommentThread>> FetchThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        // Threads-only path for the passive thread-retention observer: fetch just the review threads,
        // never the full pull request with changed-file content, so it stays cheap on every crawl cycle.
        if (!clientId.HasValue)
        {
            throw new InvalidOperationException("Forgejo pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.Forgejo, organizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId.Value, host, cancellationToken);
        var repositoryPath = await this.ResolveRepositoryPathAsync(context, host, repositoryId, cancellationToken);
        return await this.FetchExistingThreadsAsync(context, host, repositoryPath, pullRequestId, cancellationToken);
    }

    /// <summary>
    ///     Reads the pull request's own conversation. Forgejo keeps those comments on the issue timeline, not
    ///     among the review comments the rest of this adapter reads, so a question asked there is invisible
    ///     without this. Each comment is its own conversation, because Forgejo threads nothing here either.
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
            throw new InvalidOperationException("Forgejo pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.Forgejo, organizationUrl);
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
            $"Forgejo's conversation listing for pull request {pullRequestId}",
            cancellationToken);

        return comments
            .Select(comment => new PrCommentThread(
                comment.Id.ToString(CultureInfo.InvariantCulture),

                // No file and no line: this comment sits on the pull request, not on the diff.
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

                        // Mention scanning reads this listing as well as the review comments, so a question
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

    private async Task<ProviderRestPager.RestPage<ForgejoIssueCommentResponse>> GetConversationCommentPageAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/issues/{pullRequestId.ToString(CultureInfo.InvariantCulture)}/comments",
                BuildPageQuery(page, pageSize)),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo conversation lookup failed with status {(int)response.StatusCode}.");
        }

        var comments = await response.Content.ReadFromJsonAsync<IReadOnlyList<ForgejoIssueCommentResponse>>(ct) ?? [];
        return new ProviderRestPager.RestPage<ForgejoIssueCommentResponse>(
            comments,
            TotalCount: ForgejoPaginationHeaders.ReadForgejoTotalCount(response));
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
        // conversation, so every content download is omitted. The changed-file names are queried only when
        // the caller requests them.
        if (!clientId.HasValue)
        {
            throw new InvalidOperationException("Forgejo pull-request fetches require a client identifier.");
        }

        var host = new ProviderHostRef(ScmProvider.Forgejo, organizationUrl);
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
            AuthorizedIdentityName: context.AuthenticatedUsername,
            Author: ToPullRequestAuthor(host, pullRequest))
        {
            FetchedHeadSha = pullRequest.Head?.Sha,
        };
    }

    private async Task<IReadOnlyList<ForgejoPullRequestFileResponse>?> TryGetDeltaFilesAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        ForgejoPullRequestResponse pullRequest,
        IReadOnlyList<ForgejoPullRequestFileResponse> allFiles,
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

    private async Task<string> ResolveRepositoryPathAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryId,
        CancellationToken ct)
    {
        if (LooksLikeRepositoryPath(repositoryId))
        {
            return NormalizeRepositoryPath(repositoryId);
        }

        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repositories/{Uri.EscapeDataString(repositoryId)}"),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo repository lookup failed with status {(int)response.StatusCode}.");
        }

        var repository = await response.Content.ReadFromJsonAsync<ForgejoRepositoryResponse>(ct)
                         ?? throw new InvalidOperationException("Forgejo repository lookup returned an empty payload.");
        if (string.IsNullOrWhiteSpace(repository.FullName))
        {
            throw new InvalidOperationException("Forgejo repository lookup did not return a repository full name.");
        }

        return repository.FullName.Trim();
    }

    private static bool LooksLikeRepositoryPath(string repositoryId)
    {
        return !string.IsNullOrWhiteSpace(repositoryId)
               && repositoryId.Contains('/', StringComparison.Ordinal);
    }

    private static string NormalizeRepositoryPath(string repositoryPath)
    {
        return string.Join(
            '/',
            repositoryPath
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Uri.EscapeDataString));
    }

    private async Task<ForgejoPullRequestResponse> GetPullRequestAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/pulls/{pullRequestId}"),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo pull-request lookup failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<ForgejoPullRequestResponse>(ct)
               ?? throw new InvalidOperationException("Forgejo pull-request lookup returned an empty payload.");
    }

    private async Task<IReadOnlyList<ForgejoPullRequestFileResponse>> GetChangedFilesAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        CancellationToken ct)
    {
        return await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.GetChangedFilePageAsync(
                context,
                host,
                repositoryPath,
                pullRequestId,
                page,
                pageSize,
                pageCt),
            file => file.FileName,
            $"Forgejo's changed-file listing for pull request {pullRequestId}",
            ct);
    }

    private async Task<ProviderRestPager.RestPage<ForgejoPullRequestFileResponse>> GetChangedFilePageAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/pulls/{pullRequestId}/files",
                BuildPageQuery(page, pageSize)),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo changed-file lookup failed with status {(int)response.StatusCode}.");
        }

        var files = await response.Content.ReadFromJsonAsync<IReadOnlyList<ForgejoPullRequestFileResponse>>(ct)
                    ?? [];

        return new ProviderRestPager.RestPage<ForgejoPullRequestFileResponse>(
            files,
            TotalCount: ForgejoPaginationHeaders.ReadForgejoTotalCount(response));
    }

    private async Task<IReadOnlyList<ForgejoPullRequestFileResponse>?> TryGetComparedFilesAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        string baseRevision,
        string headRevision,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/compare/{Uri.EscapeDataString(baseRevision)}...{Uri.EscapeDataString(headRevision)}"),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var payload = await response.Content.ReadFromJsonAsync<ForgejoCompareResponse>(ct);
        return payload?.Files ?? [];
    }

    private async Task<List<ChangedFile>> BuildChangedFilesAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        ForgejoPullRequestResponse pullRequest,
        IReadOnlyList<ForgejoPullRequestFileResponse> files,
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
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        ForgejoPullRequestFileResponse file,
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

        // Forgejo counts the added and deleted lines of each file against the merge base. A rename counts as
        // unchanged content when Forgejo reports no added and no deleted line and both contents were read and are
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
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        string path,
        string revision,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/contents/{Uri.EscapeDataString(path)}",
                $"ref={Uri.EscapeDataString(revision)}"),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo file lookup failed with status {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<ForgejoContentResponse>(ct)
                      ?? throw new InvalidOperationException("Forgejo file lookup returned an empty payload.");
        if (string.Equals(payload.Encoding, "base64", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(payload.Content))
        {
            var raw = payload.Content.Replace("\n", string.Empty, StringComparison.Ordinal);
            return Encoding.UTF8.GetString(Convert.FromBase64String(raw));
        }

        return payload.Content;
    }

    private async Task<IReadOnlyList<PrCommentThread>> FetchExistingThreadsAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        CancellationToken ct)
    {
        var reviews = await this.GetReviewsAsync(context, host, repositoryPath, pullRequestId, ct);
        var comments = new List<ForgejoReviewCommentEnvelope>();
        foreach (var review in reviews)
        {
            var reviewComments = await this.GetReviewCommentsAsync(
                context,
                host,
                repositoryPath,
                pullRequestId,
                review.Id,
                ct);
            comments.AddRange(reviewComments.Select(comment => new ForgejoReviewCommentEnvelope(review.State, comment)));
        }

        return comments
            .GroupBy(comment => BuildThreadKey(comment.Comment))
            .Select(group => group.OrderBy(comment => comment.Comment.CreatedAt)
                .ThenBy(comment => comment.Comment.Id)
                .ToList())
            .Where(group => group.Count > 0)
            .Select(group => new PrCommentThread(
                // Forgejo has no thread object: these groups are ProPR's own, keyed on path and position, and
                // nothing the API accepts addresses one. The identifier is absent rather than borrowed from
                // the first comment, which would hand callers a handle that resolves to a comment.
                null,
                NormalizePath(group[0].Comment.Path),
                group[0].Comment.Line ?? group[0].Comment.OriginalPosition,
                group.Select(comment => ToThreadComment(comment.Comment)).ToList().AsReadOnly(),
                DetermineStatus(group)))
            .ToList()
            .AsReadOnly();
    }

    private async Task<IReadOnlyList<ForgejoPullReviewResponse>> GetReviewsAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        CancellationToken ct)
    {
        return await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.GetReviewPageAsync(
                context,
                host,
                repositoryPath,
                pullRequestId,
                page,
                pageSize,
                pageCt),
            review => review.Id.ToString(CultureInfo.InvariantCulture),
            $"Forgejo's review listing for pull request {pullRequestId}",
            ct);
    }

    private async Task<ProviderRestPager.RestPage<ForgejoPullReviewResponse>> GetReviewPageAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/pulls/{pullRequestId}/reviews",
                BuildPageQuery(page, pageSize)),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo review lookup failed with status {(int)response.StatusCode}.");
        }

        var reviews = await response.Content.ReadFromJsonAsync<IReadOnlyList<ForgejoPullReviewResponse>>(ct)
                      ?? [];

        return new ProviderRestPager.RestPage<ForgejoPullReviewResponse>(
            reviews,
            TotalCount: ForgejoPaginationHeaders.ReadForgejoTotalCount(response));
    }

    // Forgejo clamps a requested page size to the host's configured maximum response length, which is why the
    // read follows the total it reports rather than counting requests. The first page asks for a size and no
    // page number, which is the request a single-page collection made before it was read across pages.
    private static string BuildPageQuery(int page, int pageSize)
    {
        var size = $"limit={pageSize.ToString(CultureInfo.InvariantCulture)}";

        return page <= 1 ? size : $"page={page.ToString(CultureInfo.InvariantCulture)}&{size}";
    }

    private async Task<IReadOnlyList<ForgejoPullReviewCommentResponse>> GetReviewCommentsAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int pullRequestId,
        long reviewId,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/pulls/{pullRequestId}/reviews/{reviewId}/comments"),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo review-comment lookup failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<IReadOnlyList<ForgejoPullReviewCommentResponse>>(ct)
               ?? [];
    }

    private static PrThreadComment ToThreadComment(ForgejoPullReviewCommentResponse comment)
    {
        var externalUserId = comment.User?.Login;
        Guid? stableAuthorId = string.IsNullOrWhiteSpace(externalUserId)
            ? null
            : StableGuidGenerator.Create(externalUserId);

        // The account's numeric id, so one person is the same identifier whether they opened the pull request
        // or commented on it. A comment the payload names no user on, and a user object without an id, both
        // leave it absent: Forgejo issues no account id of zero, so a zero here comes from the field being
        // missing and naming an account by it would merge two people into one.
        var nativeAuthorId = comment.User?.Id is > 0 and { } userId
            ? userId.ToString(CultureInfo.InvariantCulture)
            : null;

        return new PrThreadComment(
            comment.User?.Login ?? "Unknown",
            comment.Body ?? string.Empty,
            stableAuthorId,
            comment.Id,
            comment.CreatedAt,
            AuthorNativeId: nativeAuthorId);
    }

    private static string BuildThreadKey(ForgejoPullReviewCommentResponse comment)
    {
        if (!string.IsNullOrWhiteSpace(comment.Path))
        {
            var lineNumber = comment.Position ?? comment.OriginalPosition ?? 0;
            return $"{comment.Path}:{lineNumber}";
        }

        return $"comment:{comment.Id}";
    }

    private static string DetermineStatus(IReadOnlyList<ForgejoReviewCommentEnvelope> comments)
    {
        return comments.Any(comment => string.Equals(
            comment.ReviewState,
            "APPROVED",
            StringComparison.OrdinalIgnoreCase))
            ? "Fixed"
            : "Active";
    }

    private static ChangeType MapChangeType(string? status)
    {
        return status?.Trim().ToLowerInvariant() switch
        {
            "added" => ChangeType.Add,
            "removed" => ChangeType.Delete,
            "renamed" => ChangeType.Rename,
            _ => ChangeType.Edit,
        };
    }

    // "user" carries the author: "id" is the identifier, "login" the login, "full_name" the display name.
    // Forgejo states nothing about an account being a bot on this payload, so the signal stays absent rather
    // than being guessed from the login.
    private static PullRequestAuthor? ToPullRequestAuthor(
        ProviderHostRef host,
        ForgejoPullRequestResponse pullRequest)
    {
        if (pullRequest.User?.Id is not { } userId)
        {
            return null;
        }

        return new PullRequestAuthor(
            host,
            userId.ToString(CultureInfo.InvariantCulture),
            pullRequest.User.Login,
            pullRequest.User.FullName);
    }

    private static PrStatus MapStatus(ForgejoPullRequestResponse pullRequest)
    {
        if (pullRequest.Merged || pullRequest.MergedAt is not null)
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

    private static HashSet<string> BuildDeltaPathSet(IEnumerable<ForgejoPullRequestFileResponse> files)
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

    private static bool IsDeltaFile(ForgejoPullRequestFileResponse file, IReadOnlySet<string> deltaPaths)
    {
        return (NormalizePath(file.FileName) is { } filePath && deltaPaths.Contains(filePath))
               || (NormalizePath(file.PreviousFileName) is { } previousPath && deltaPaths.Contains(previousPath));
    }

    private sealed record ForgejoRepositoryResponse(
        [property: JsonPropertyName("full_name")]
        string? FullName);

    private sealed record ForgejoIssueCommentResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("user")] ForgejoCommentUserResponse? User);

    private sealed record ForgejoCommentUserResponse(
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("id")] long? Id);

    private sealed record ForgejoPullRequestResponse(
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("merged")] bool Merged,
        [property: JsonPropertyName("merged_at")]
        DateTimeOffset? MergedAt,
        [property: JsonPropertyName("head")] ForgejoBranchRefResponse? Head,
        [property: JsonPropertyName("base")] ForgejoBranchRefResponse? Base,
        [property: JsonPropertyName("user")] ForgejoPullRequestUserResponse? User);

    private sealed record ForgejoPullRequestUserResponse(
        [property: JsonPropertyName("id")] long? Id,
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("full_name")]
        string? FullName);

    private sealed record ForgejoBranchRefResponse(
        [property: JsonPropertyName("ref")] string? Ref,
        [property: JsonPropertyName("sha")] string? Sha);

    private sealed record ForgejoPullRequestFileResponse(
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

    private sealed record ForgejoCompareResponse([property: JsonPropertyName("files")] IReadOnlyList<ForgejoPullRequestFileResponse>? Files);

    private sealed record ForgejoContentResponse(
        [property: JsonPropertyName("content")]
        string? Content,
        [property: JsonPropertyName("encoding")]
        string? Encoding);

    private sealed record ForgejoPullReviewResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("state")] string? State);

    private sealed record ForgejoPullReviewCommentResponse(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("position")]
        int? Position,
        [property: JsonPropertyName("original_position")]
        int? OriginalPosition,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset CreatedAt,
        [property: JsonPropertyName("user")] ForgejoUserResponse? User)
    {
        [JsonPropertyName("diff_hunk")]
        public string? DiffHunk { get; init; }

        [JsonPropertyName("extra_lines_count")]
        public int? ExtraLines { get; init; }

        /// <summary>The line on the new side in the revision on which the author wrote the comment.</summary>
        [JsonIgnore]
        public int? Line => ForgejoCommentLine.OnNewSide(this.Position, this.DiffHunk, this.ExtraLines);
    }

    private sealed record ForgejoUserResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("login")] string? Login);

    private sealed record ForgejoReviewCommentEnvelope(string? ReviewState, ForgejoPullReviewCommentResponse Comment);
}
