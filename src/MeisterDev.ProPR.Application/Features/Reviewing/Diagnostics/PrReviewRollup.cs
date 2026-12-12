// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;

/// <summary>The token totals of a set of review jobs and their breakdown by connection category and model.</summary>
/// <param name="Breakdown">The breakdown, one entry per connection category and model.</param>
/// <param name="TotalInput">The input tokens of the jobs.</param>
/// <param name="TotalOutput">The output tokens of the jobs.</param>
/// <param name="BreakdownConsistent">
///     Whether the breakdown of every job adds up to the tokens that the job recorded, as
///     <see cref="PrReviewRollup.BreakdownAddsUp" /> decides it. A job that recorded tokens without a breakdown makes it
///     inconsistent, and so does a job whose breakdown holds more tokens than the job recorded.
/// </param>
/// <param name="UsageMissingFromBreakdown">
///     Whether the breakdown of a job leaves out part of the tokens the job recorded, so a cost computed from the
///     breakdown is incomplete. See <see cref="PrReviewRollup.MissesUsage" />.
/// </param>
public sealed record PrTokenRollup(
    IReadOnlyList<TokenBreakdownEntry> Breakdown,
    long TotalInput,
    long TotalOutput,
    bool BreakdownConsistent,
    bool UsageMissingFromBreakdown);

/// <summary>The estimated cost of a set of review jobs or thread passes.</summary>
/// <param name="TotalEstimatedCostUsd">The cost, or null when no priced spend was recorded.</param>
/// <param name="CostIsApproximate">Whether part of the spend had no known price.</param>
public sealed record PrCostRollup(decimal? TotalEstimatedCostUsd, bool CostIsApproximate);

/// <summary>The coordinates of a pull request in one client, as the review jobs, the index and the memory records store them.</summary>
/// <param name="ProviderScopePath">The scope coordinate.</param>
/// <param name="ProviderProjectKey">The project coordinate.</param>
/// <param name="RepositoryId">The repository coordinate.</param>
public sealed record PrCoordinates(string ProviderScopePath, string ProviderProjectKey, string RepositoryId);

/// <summary>The memory records of a pull request in one client.</summary>
/// <param name="OriginatedMemoryCount">How many memory records originated from resolved threads of the pull request.</param>
/// <param name="OriginatedMemories">The newest of these records.</param>
/// <param name="ContributedMemoryCount">How many records of other pull requests contributed to the listed reviews.</param>
/// <param name="ContributedMemories">The contributing records that still exist.</param>
public sealed record PrMemoryRollup(
    int OriginatedMemoryCount,
    IReadOnlyList<ThreadMemorySummaryDto> OriginatedMemories,
    int ContributedMemoryCount,
    IReadOnlyList<ContributingMemorySummaryDto> ContributedMemories);

/// <summary>
///     Computes the totals, the cost, the memory records and the pending review that the review summaries of a pull
///     request show. The PR view and the summary endpoint for the browser extension use the same rules.
/// </summary>
public static class PrReviewRollup
{
    /// <summary>How much of a stored resolution summary the views render.</summary>
    public const int ResolutionSummaryExcerptLength = 200;

    /// <summary>Most memories originating in a pull request that a view lists.</summary>
    public const int OriginatedMemoryLimit = 50;

    /// <summary>Most external contributing memories a view resolves for display.</summary>
    public const int ContributingMemoryDetailLimit = 50;

    /// <summary>
    ///     Adds up the tokens of the jobs and merges their breakdowns by connection category, model and logical model. An
    ///     entry of a logical model and an entry of the same model used directly stay apart, so the label of a merged
    ///     entry names the role of all its usage.
    /// </summary>
    public static PrTokenRollup AggregateTokens(IEnumerable<PrJobSummaryDto> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var breakdown = new List<TokenBreakdownEntry>();
        long totalInput = 0;
        long totalOutput = 0;
        var breakdownConsistent = true;
        var usageMissingFromBreakdown = false;
        foreach (var job in jobs)
        {
            var recordedInput = job.TotalInputTokens ?? 0;
            var recordedOutput = job.TotalOutputTokens ?? 0;
            var breakdownInput = job.TokenBreakdown.Sum(entry => entry.TotalInputTokens);
            var breakdownOutput = job.TokenBreakdown.Sum(entry => entry.TotalOutputTokens);
            totalInput += recordedInput;
            totalOutput += recordedOutput;
            breakdownConsistent &= BreakdownAddsUp(recordedInput, recordedOutput, breakdownInput, breakdownOutput);
            usageMissingFromBreakdown |= MissesUsage(recordedInput, recordedOutput, breakdownInput, breakdownOutput);
            foreach (var entry in job.TokenBreakdown)
            {
                var existing = breakdown.Find(e =>
                    e.ConnectionCategory == entry.ConnectionCategory && e.ModelId == entry.ModelId &&
                    string.Equals(e.LogicalModelName, entry.LogicalModelName, StringComparison.Ordinal));
                if (existing is not null)
                {
                    breakdown.Remove(existing);
                    breakdown.Add(
                        existing with
                        {
                            TotalInputTokens = existing.TotalInputTokens + entry.TotalInputTokens,
                            TotalOutputTokens = existing.TotalOutputTokens + entry.TotalOutputTokens,
                            TotalCachedInputTokens = existing.TotalCachedInputTokens + entry.TotalCachedInputTokens,
                            TotalCacheWriteTokens = existing.TotalCacheWriteTokens + entry.TotalCacheWriteTokens,
                            TotalReasoningTokens = existing.TotalReasoningTokens + entry.TotalReasoningTokens,
                            EstimatedCostUsd = SumNullableCost(existing.EstimatedCostUsd, entry.EstimatedCostUsd),
                            CostIsApproximate = existing.CostIsApproximate || entry.CostIsApproximate
                                                                           || existing.EstimatedCostUsd.HasValue != entry.EstimatedCostUsd.HasValue,
                        });
                }
                else
                {
                    breakdown.Add(entry);
                }
            }
        }

        return new PrTokenRollup(breakdown, totalInput, totalOutput, breakdownConsistent, usageMissingFromBreakdown);
    }

    /// <summary>
    ///     Whether the breakdown of one job adds up to the tokens that the job recorded: its input tokens and its output
    ///     tokens are equal to those of its usable breakdown entries. The check runs per job, so a job whose breakdown
    ///     holds too many tokens and a job whose breakdown holds too few do not cancel out in the sums over several jobs.
    ///     The SQL reader of the PR view applies the same rule.
    /// </summary>
    /// <param name="recordedInput">The input tokens that the job recorded.</param>
    /// <param name="recordedOutput">The output tokens that the job recorded.</param>
    /// <param name="breakdownInput">The input tokens of the usable breakdown entries of the job.</param>
    /// <param name="breakdownOutput">The output tokens of the usable breakdown entries of the job.</param>
    public static bool BreakdownAddsUp(long recordedInput, long recordedOutput, long breakdownInput, long breakdownOutput) =>
        breakdownInput == recordedInput && breakdownOutput == recordedOutput;

    /// <summary>
    ///     Whether the breakdown of one job leaves out part of the tokens that the job recorded. The cost of a job counts as
    ///     complete when the tokens of its usable breakdown entries add up to its recorded input and output tokens. An empty
    ///     breakdown, a breakdown that does not deserialize and a breakdown with rejected or missing entries cover less,
    ///     so the cost computed from them leaves out spend. A job that recorded no tokens leaves nothing out. The SQL reader
    ///     of the PR view applies the same rule.
    /// </summary>
    /// <param name="recordedInput">The input tokens that the job recorded.</param>
    /// <param name="recordedOutput">The output tokens that the job recorded.</param>
    /// <param name="breakdownInput">The input tokens of the usable breakdown entries of the job.</param>
    /// <param name="breakdownOutput">The output tokens of the usable breakdown entries of the job.</param>
    public static bool MissesUsage(long recordedInput, long recordedOutput, long breakdownInput, long breakdownOutput) =>
        (recordedInput > 0 || recordedOutput > 0) && !BreakdownAddsUp(recordedInput, recordedOutput, breakdownInput, breakdownOutput);

    /// <summary>
    ///     Adds up the cost of a breakdown. The cost is null when no tier is priced, and approximate when a tier is
    ///     approximate or priced and unpriced tiers are mixed. Tokens that a job recorded and its breakdown leaves out count
    ///     as unpriced usage, so a priced breakdown next to them gives an approximate cost.
    /// </summary>
    /// <param name="breakdown">The merged breakdown of the jobs.</param>
    /// <param name="usageMissingFromBreakdown">Whether the breakdown of one of the jobs leaves out part of its tokens.</param>
    public static PrCostRollup AggregateCost(IReadOnlyList<TokenBreakdownEntry> breakdown, bool usageMissingFromBreakdown)
    {
        ArgumentNullException.ThrowIfNull(breakdown);
        var anyPricedTier = breakdown.Any(e => e.EstimatedCostUsd.HasValue);
        var anyUnpricedTier = usageMissingFromBreakdown || breakdown.Any(e => !e.EstimatedCostUsd.HasValue);
        var totalEstimatedCostUsd = anyPricedTier
            ? breakdown.Sum(e => e.EstimatedCostUsd ?? 0m)
            : (decimal?)null;
        var costIsApproximate = breakdown.Any(e => e.CostIsApproximate) || (anyPricedTier && anyUnpricedTier);
        return new PrCostRollup(totalEstimatedCostUsd, costIsApproximate);
    }

    /// <summary>Adds up the cost of thread passes; null when no pass recorded priced spend.</summary>
    public static PrCostRollup AggregateThreadPassCost(IEnumerable<PrThreadPassSummaryDto> passes)
    {
        ArgumentNullException.ThrowIfNull(passes);
        var list = passes.ToList();
        var anyPriced = list.Any(pass => pass.TotalEstimatedCostUsd.HasValue);
        return new PrCostRollup(
            anyPriced ? list.Sum(pass => pass.TotalEstimatedCostUsd ?? 0m) : null,
            list.Any(pass => pass.CostIsApproximate));
    }

    /// <summary>
    ///     Returns pending revision metadata when the revision differs from the last reviewed revision. The UI and the
    ///     browser extension use the same comparison to decide whether to offer a review.
    /// </summary>
    /// <remarks>
    ///     Reviewing a pending revision updates the reviewed watermark. Equal revision keys indicate that no pending
    ///     review remains, without requiring another write to clear the pending watermark.
    /// </remarks>
    public static PendingReviewDto? ResolvePendingReview(PrReviewWatermark? scan)
    {
        if (scan is null || string.IsNullOrEmpty(scan.PendingReviewRevisionKey))
        {
            return null;
        }

        if (string.Equals(scan.PendingReviewRevisionKey, scan.LastProcessedCommitId, StringComparison.Ordinal))
        {
            return null;
        }

        return new PendingReviewDto(
            scan.PendingReviewRevisionKey,
            string.IsNullOrEmpty(scan.LastProcessedCommitId) ? null : scan.LastProcessedCommitId,
            scan.PendingReviewDetectedAt);
    }

    /// <summary>
    ///     Reads the memory records that originated from the pull request and the external records that contributed to
    ///     its reviews, as the contribution samples of the review protocols name them.
    /// </summary>
    public static Task<PrMemoryRollup> ReadMemoriesAsync(
        IThreadMemoryRepository memoryRepository,
        Guid clientId,
        string providerScopePath,
        string providerProjectKey,
        string repositoryId,
        int pullRequestId,
        IReadOnlyList<string> contributionPayloads,
        CancellationToken ct) =>
        ReadMemoriesAsync(
            memoryRepository,
            clientId,
            [new PrCoordinates(providerScopePath, providerProjectKey, repositoryId)],
            pullRequestId,
            contributionPayloads,
            ct);

    /// <summary>
    ///     Reads the memory records that originated from the pull request under any of the given coordinates, and the
    ///     external records that contributed to its reviews, as the contribution samples of the review protocols name
    ///     them.
    /// </summary>
    /// <remarks>
    ///     The memory store compares the coordinates exactly, and the index and the review jobs of a client can spell the
    ///     coordinates of the same pull request differently, so the caller passes every spelling it knows. A contributing
    ///     record counts as external unless it originated from the pull request. ProPR checks this against every
    ///     originated record, and the count of external records covers all of them, also when only the first
    ///     <see cref="ContributingMemoryDetailLimit" /> are resolved for display.
    /// </remarks>
    public static async Task<PrMemoryRollup> ReadMemoriesAsync(
        IThreadMemoryRepository memoryRepository,
        Guid clientId,
        IReadOnlyCollection<PrCoordinates> coordinates,
        int pullRequestId,
        IReadOnlyList<string> contributionPayloads,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(memoryRepository);
        ArgumentNullException.ThrowIfNull(coordinates);
        ArgumentNullException.ThrowIfNull(contributionPayloads);
        var distinct = coordinates.Distinct().ToList();
        var originated = new List<ThreadMemoryDigestDto>();
        var originatedCount = 0;
        foreach (var coordinate in distinct)
        {
            var digests = await memoryRepository.GetDigestsForPullRequestAsync(
                clientId,
                coordinate.ProviderScopePath,
                coordinate.ProviderProjectKey,
                coordinate.RepositoryId,
                pullRequestId,
                MemorySource.ThreadResolved,
                OriginatedMemoryLimit,
                ct).ConfigureAwait(false);
            originatedCount += digests.TotalCount;
            originated.AddRange(digests.Items);
        }

        var originatedMemories = originated
            .DistinctBy(r => r.Id)
            .OrderByDescending(r => r.UpdatedAt)
            .Take(OriginatedMemoryLimit)
            .Select(r => new ThreadMemorySummaryDto(
                r.Id,
                r.ThreadId,
                r.FilePath,
                Excerpt(r.ResolutionSummary),
                r.MemorySource,
                r.UpdatedAt,
                r.ResolutionIntent,
                r.ResolutionClarity))
            .ToList()
            .AsReadOnly();

        var contributingMemoryIds = CollectContributingMemoryIds(contributionPayloads);
        var originatedIds = new HashSet<Guid>(originated.Select(r => r.Id));
        var unlisted = contributingMemoryIds.Where(id => !originatedIds.Contains(id)).ToList();
        if (unlisted.Count > 0)
        {
            foreach (var coordinate in distinct)
            {
                originatedIds.UnionWith(
                    await memoryRepository.FilterIdsByPullRequestAsync(
                        clientId,
                        coordinate.ProviderScopePath,
                        coordinate.ProviderProjectKey,
                        coordinate.RepositoryId,
                        pullRequestId,
                        MemorySource.ThreadResolved,
                        unlisted,
                        ct).ConfigureAwait(false));
            }
        }

        var externalContributingIds = contributingMemoryIds.Where(id => !originatedIds.Contains(id)).ToList();
        var contributingMemories = await ResolveContributingMemoriesAsync(memoryRepository, clientId, externalContributingIds, ct)
            .ConfigureAwait(false);
        return new PrMemoryRollup(originatedCount, originatedMemories, externalContributingIds.Count, contributingMemories);
    }

    /// <summary>Caps a stored resolution summary to the length the read surfaces display.</summary>
    public static string Excerpt(string resolutionSummary)
    {
        ArgumentNullException.ThrowIfNull(resolutionSummary);
        return resolutionSummary.Length > ResolutionSummaryExcerptLength
            ? resolutionSummary[..ResolutionSummaryExcerptLength]
            : resolutionSummary;
    }

    private static HashSet<Guid> CollectContributingMemoryIds(IReadOnlyList<string> payloads)
    {
        var contributingMemoryIds = new HashSet<Guid>();
        foreach (var payload in payloads)
        {
            AddContributingMemoryIdsFromEvent(payload, contributingMemoryIds);
        }

        return contributingMemoryIds;
    }

    private static void AddContributingMemoryIdsFromEvent(string inputTextSample, HashSet<Guid> sink)
    {
        try
        {
            using var doc = JsonDocument.Parse(inputTextSample);

            // The shapes of the root, of the value and of its items are checked first. Reading a property of a root that
            // is no object, enumerating a value that is no array, or reading a GUID from an item that is no string throws
            // InvalidOperationException, not JsonException, so the catch below would not hold it, and one sample of
            // another shape would fail the whole response.
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("contributingMemoryIds", out var idsEl) ||
                idsEl.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var idEl in idsEl.EnumerateArray())
            {
                if (idEl.ValueKind == JsonValueKind.String && idEl.TryGetGuid(out var memId))
                {
                    sink.Add(memId);
                }
            }
        }
        catch (JsonException)
        {
            // The captured event body is a best-effort diagnostic sample; skip it if it isn't valid JSON.
        }
    }

    private static async Task<IReadOnlyList<ContributingMemorySummaryDto>> ResolveContributingMemoriesAsync(
        IThreadMemoryRepository memoryRepository,
        Guid clientId,
        IReadOnlyList<Guid> externalContributingIds,
        CancellationToken ct)
    {
        // These are record identifiers, so a keyed lookup resolves them regardless of how large the client's memory
        // corpus is, and returns no result for ids that do not belong to this client or whose record was deleted. The
        // ids are resolved in batches until the display limit is filled with existing records or the ids run out, so
        // deleted records do not use up the limit. The count reported alongside this list covers every id either way.
        var digests = new List<ThreadMemoryDigestDto>();
        for (var offset = 0;
             offset < externalContributingIds.Count && digests.Count < ContributingMemoryDetailLimit;
             offset += ContributingMemoryDetailLimit)
        {
            var batch = externalContributingIds.Skip(offset).Take(ContributingMemoryDetailLimit).ToList();
            digests.AddRange(await memoryRepository.GetDigestsByIdsAsync(clientId, batch, ct).ConfigureAwait(false));
        }

        return digests
            .Take(ContributingMemoryDetailLimit)
            .Select(r => new ContributingMemorySummaryDto(
                r.Id,
                r.MemorySource,
                r.RepositoryId,
                r.PullRequestId > 0 ? r.PullRequestId : null,
                r.FilePath,
                Excerpt(r.ResolutionSummary),
                null))
            .ToList();
    }

    private static decimal? SumNullableCost(decimal? left, decimal? right)
    {
        if (left is null && right is null)
        {
            return null;
        }

        return (left ?? 0m) + (right ?? 0m);
    }
}
