// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;

/// <summary>
///     Scenario-backed thread-memory repository for offline review execution.
/// </summary>
public sealed class FixtureThreadMemoryRepository(IReviewEvaluationFixtureAccessor fixtureAccessor) : IThreadMemoryRepository
{
    public Task UpsertAsync(ThreadMemoryRecord record, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    public Task BulkUpsertAsync(IEnumerable<ThreadMemoryRecord> records, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    public Task<bool> RemoveByThreadAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        string threadId, CancellationToken ct = default)
    {
        return Task.FromResult(false);
    }

    public Task<bool> RemoveByIdAsync(Guid id, Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(false);
    }

    public Task<PagedResult<ThreadMemoryRecord>> GetPagedAsync(
        Guid clientId,
        string? search,
        int page,
        int pageSize,
        MemorySource? source = null,
        string? repositoryId = null,
        int? pullRequestId = null,
        CancellationToken ct = default)
    {
        return Task.FromResult(new PagedResult<ThreadMemoryRecord>([], 0, page, pageSize));
    }

    public Task<IReadOnlyList<ThreadMemoryDigestDto>> GetDigestsByIdsAsync(
        Guid clientId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ThreadMemoryDigestDto>>([]);
    }

    public Task<PagedResult<ThreadMemoryDigestDto>> GetDigestsForPullRequestAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        MemorySource source,
        int limit,
        CancellationToken ct = default)
    {
        return Task.FromResult(new PagedResult<ThreadMemoryDigestDto>([], 0, 1, limit));
    }

    public Task<IReadOnlyList<Guid>> FilterIdsByPullRequestAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        MemorySource source,
        IReadOnlyCollection<Guid> ids,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    public Task<IReadOnlyList<ThreadMemoryMatchDto>> FindSimilarAsync(
        Guid clientId,
        float[] queryVector,
        int topN,
        float minSimilarity,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ThreadMemoryMatchDto>>(this.GetMatches(topN, null));
    }

    public Task<IReadOnlyList<ThreadMemoryMatchDto>> FindByFilePathAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        string filePath,
        int topN,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ThreadMemoryMatchDto>>(this.GetMatches(topN, filePath));
    }

    public Task<IReadOnlyList<ThreadMemoryMatchDto>> FindSimilarInPullRequestAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        float[] queryVector,
        int topN,
        float minSimilarity,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ThreadMemoryMatchDto>>(this.GetMatches(topN, null));
    }

    public Task<IReadOnlyList<ThreadMemoryMatchDto>> FindByPullRequestFilePathAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string filePath,
        int topN,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ThreadMemoryMatchDto>>(this.GetMatches(topN, filePath));
    }

    private IReadOnlyList<ThreadMemoryMatchDto> GetMatches(int topN, string? filePath)
    {
        var matches = fixtureAccessor.Scenario?.ThreadMemory?.MatchesOrEmpty ?? [];

        var projected = matches.Select((match, index) => new ThreadMemoryMatchDto(
            match.MemoryRecordId ?? CreateDeterministicGuid(fixtureAccessor.Fixture?.FixtureId, fixtureAccessor.ScenarioId, match.ThreadId, index),
            match.ThreadId,
            match.FilePath,
            match.ResolutionSummary,
            match.SimilarityScore,
            match.MatchSource,
            match.Source,
            match.Intent,
            match.Clarity));

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            projected = projected.Where(match =>
                string.Equals(match.FilePath, filePath, StringComparison.Ordinal));
        }

        return projected
            .OrderByDescending(match => match.SimilarityScore)
            .ThenBy(match => match.ThreadId)
            .Take(Math.Max(0, topN))
            .ToList();
    }

    private static Guid CreateDeterministicGuid(string? fixtureId, string? scenarioId, string threadId, int index)
    {
        var seed = $"{fixtureId ?? string.Empty}|{scenarioId ?? string.Empty}|{threadId}|{index}";
        var bytes = Encoding.UTF8.GetBytes(seed);
        var guidBytes = new byte[16];
        for (var position = 0; position < bytes.Length; position++)
        {
            guidBytes[position % guidBytes.Length] ^= bytes[position];
        }

        return new Guid(guidBytes);
    }
}
