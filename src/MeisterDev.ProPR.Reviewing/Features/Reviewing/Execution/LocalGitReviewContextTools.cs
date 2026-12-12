// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;

internal sealed class LocalGitReviewContextTools(
    ProCursorReviewContextDto? symbolReviewContext,
    IReviewRepositoryWorkspace workspace,
    IProCursorGateway proCursorGateway,
    IOptions<AiReviewOptions> options,
    ReviewContextToolsRequest request,
    ILogger logger,
    IStructuralCodeAnalyzer? structuralAnalyzer = null,
    IScmProviderRegistry? providerRegistry = null)
    : ProviderReviewContextToolsBase(
        symbolReviewContext,
        proCursorGateway,
        options,
        request.CodeReview,
        request.SourceBranch,
        request.IterationId,
        request.ClientId,
        request.KnowledgeSourceIds,
        logger,
        request.ProviderScopePath,
        request.TargetBranch,
        request.ChangedPathSnapshots,
        structuralAnalyzer,
        providerRegistry,
        request.MaxFileSizeBytes), IAsyncDisposable
{
    private readonly string? _normalizedTargetBranch = string.IsNullOrWhiteSpace(request.TargetBranch)
        ? null
        : NormalizeBranchName(request.TargetBranch!);

    public ValueTask DisposeAsync()
    {
        return workspace.DisposeAsync();
    }

    protected override Task<IReadOnlyList<ChangedFileSummary>> LoadChangedFilesAsync(CancellationToken ct)
    {
        return workspace.GetChangedFilesAsync(ct);
    }

    protected override Task<IReadOnlyList<string>> LoadFileTreeAsync(string normalizedBranch, CancellationToken ct)
    {
        return workspace.GetFileTreeAsync(this.ResolveBranchSide(normalizedBranch), ct);
    }

    protected internal override Task<string?> FetchRawFileContentAsync(string normalizedPath, string normalizedBranch, CancellationToken ct)
    {
        return workspace.ReadFileAsync(this.NormalizePath(normalizedPath), this.ResolveBranchSide(normalizedBranch), ct);
    }

    /// <remarks>
    ///     Leading and trailing whitespace is part of the path. The repository file listing reports names as
    ///     the revision stores them, so trimming here would send a different path to the read than the one
    ///     the listing offered.
    /// </remarks>
    protected override string NormalizePath(string path)
    {
        return path.TrimStart('/').Replace('\\', '/');
    }

    internal Task<string?> GetUnifiedDiffAsync(string path, CancellationToken ct)
    {
        return workspace.GetUnifiedDiffAsync(this.NormalizePath(path), null, ct);
    }

    private string ResolveBranchSide(string normalizedBranch)
    {
        if (this._normalizedTargetBranch is not null &&
            string.Equals(normalizedBranch, this._normalizedTargetBranch, StringComparison.OrdinalIgnoreCase))
        {
            return RepositorySearchBranchSides.Target;
        }

        return RepositorySearchBranchSides.Source;
    }

    private static string NormalizeBranchName(string branch)
    {
        return branch.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase)
            ? branch["refs/heads/".Length..]
            : branch.Trim();
    }
}
