// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Stub;

/// <summary>
///     No-op implementation of <see cref="IReviewContextToolsFactory" /> used when ADO_STUB_PR is enabled.
///     Returns a <see cref="NullReviewContextTools" /> instance that produces empty results for all tool calls.
/// </summary>
public sealed class StubReviewContextToolsFactory : IReviewContextToolsFactory, IProviderReviewContextToolsFactory
{
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    /// <inheritdoc />
    public IReviewContextTools Create(ReviewContextToolsRequest request)
    {
        return new NullReviewContextTools();
    }
}

/// <summary>No-op <see cref="IReviewContextTools" /> that returns empty results for all calls.</summary>
internal sealed class NullReviewContextTools : IReviewContextTools, IProCursorAvailabilityAware
{
    public bool SupportsProCursorTools => false;

    /// <inheritdoc />
    public Task<IReadOnlyList<ChangedFileSummary>> GetChangedFilesAsync(CancellationToken ct)
    {
        return Task.FromResult<IReadOnlyList<ChangedFileSummary>>([]);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetFileTreeAsync(string branch, CancellationToken ct)
    {
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    /// <inheritdoc />
    public Task<string> GetFileContentAsync(
        string path,
        string branch,
        int startLine,
        int endLine,
        CancellationToken ct)
    {
        return Task.FromResult("");
    }

    /// <inheritdoc />
    public Task<RepositorySearchResult> SearchSourceRepoAsync(string searchTerm, string? fileMask, CancellationToken ct)
    {
        return Task.FromResult(
            new RepositorySearchResult(
                RepositorySearchStatuses.NoMatch,
                RepositorySearchBranchSides.Source,
                RepositorySearchPathScopes.Repository,
                fileMask,
                [],
                [],
                false));
    }

    /// <inheritdoc />
    public Task<RepositorySearchResult> SearchSourceChangedFilesAsync(string searchTerm, string? fileMask, CancellationToken ct)
    {
        return Task.FromResult(
            new RepositorySearchResult(
                RepositorySearchStatuses.NoMatch,
                RepositorySearchBranchSides.Source,
                RepositorySearchPathScopes.ChangedFiles,
                fileMask,
                [],
                [],
                false));
    }

    /// <inheritdoc />
    public Task<RepositorySearchResult> SearchTargetRepoAsync(string searchTerm, string? fileMask, CancellationToken ct)
    {
        return Task.FromResult(
            new RepositorySearchResult(
                RepositorySearchStatuses.NoMatch,
                RepositorySearchBranchSides.Target,
                RepositorySearchPathScopes.Repository,
                fileMask,
                [],
                [],
                false));
    }

    /// <inheritdoc />
    public Task<RepositorySearchResult> SearchTargetChangedFilesAsync(string searchTerm, string? fileMask, CancellationToken ct)
    {
        return Task.FromResult(
            new RepositorySearchResult(
                RepositorySearchStatuses.NoMatch,
                RepositorySearchBranchSides.Target,
                RepositorySearchPathScopes.ChangedFiles,
                fileMask,
                [],
                [],
                false));
    }

    /// <inheritdoc />
    public Task<CodeSearchResult> SearchCodeAsync(CodeSearchRequest request, CancellationToken ct)
    {
        return Task.FromResult(
            new CodeSearchResult(
                RepositorySearchStatuses.NoMatch,
                request.BranchSide,
                request.PathScope,
                request.SearchMode,
                request.Filters,
                [],
                [],
                false));
    }

    /// <inheritdoc />
    public Task<PathSearchResult> SearchPathsAsync(PathSearchRequest request, CancellationToken ct)
    {
        return Task.FromResult(
            new PathSearchResult(
                RepositorySearchStatuses.NoMatch,
                request.BranchSide,
                request.PathScope,
                request.MatchMode,
                request.Filters,
                [],
                [],
                false));
    }

    /// <inheritdoc />
    public Task<RepositoryOverview> GetRepositoryOverviewAsync(string branchSide, CancellationToken ct)
    {
        return Task.FromResult(RepositoryOverview.CreateBlocked(branchSide, RepositorySearchStatuses.NoMatch));
    }

    /// <inheritdoc />
    public Task<FileNeighborhood> GetFileNeighborhoodAsync(string filePath, string branchSide, CancellationToken ct)
    {
        return Task.FromResult(FileNeighborhood.CreateBlocked(branchSide, filePath, RepositorySearchStatuses.NoMatch));
    }

    /// <inheritdoc />
    public Task<ProCursorKnowledgeAnswerDto> AskProCursorKnowledgeAsync(string question, CancellationToken ct)
    {
        return Task.FromResult(
            new ProCursorKnowledgeAnswerDto(
                "unavailable",
                [],
                "ProCursor knowledge retrieval is unavailable in stub review mode."));
    }

    /// <inheritdoc />
    public Task<ProCursorSymbolInsightDto> GetProCursorSymbolInfoAsync(
        string symbol,
        string? queryMode,
        int? maxRelations,
        CancellationToken ct)
    {
        return Task.FromResult(
            new ProCursorSymbolInsightDto(
                "unavailable",
                null,
                false,
                false,
                null,
                []));
    }

    /// <inheritdoc />
    public Task<ReferenceLookupResult> FindReferencesAsync(SymbolReferenceQuery query, CancellationToken ct)
    {
        return Task.FromResult(ReferenceLookupResult.UnavailableResult);
    }

    /// <inheritdoc />
    public Task<DefinitionLookupResult> GetDefinitionAsync(SymbolReferenceQuery query, CancellationToken ct)
    {
        return Task.FromResult(DefinitionLookupResult.UnavailableResult);
    }

    /// <inheritdoc />
    public Task<LinkedItemDetails?> GetLinkedItemDetailsAsync(string providerKey, CancellationToken ct)
    {
        return Task.FromResult<LinkedItemDetails?>(null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LinkedItemComment>> GetLinkedItemDiscussionAsync(string providerKey, CancellationToken ct)
    {
        return Task.FromResult<IReadOnlyList<LinkedItemComment>>([]);
    }

    /// <inheritdoc />
    public Task<LinkedItem?> ResolveLinkedItemAsync(string relatedTargetKey, CancellationToken ct)
    {
        return Task.FromResult<LinkedItem?>(null);
    }
}
