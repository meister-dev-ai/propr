// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Default <see cref="IFindingDeduplicator" />: the existing token-set Jaccard behavior. Same-file
///     near-duplicates are collapsed by <see cref="FindingDeduplicator.CollapseSameFileDuplicates" /> and
///     cross-file root-cause duplicates are consolidated by <see cref="FindingDeduplicator.Deduplicate" />, in
///     exactly the order the synthesis inlet has always applied them.
/// </summary>
public sealed class TokenJaccardFindingDeduplicator : IFindingDeduplicator
{
    /// <inheritdoc />
    public Task<FindingDeduplicationResult> DeduplicateAsync(
        IReadOnlyList<ReviewComment> comments,
        Guid clientId,
        CancellationToken ct = default)
    {
        _ = clientId;
        var merges = new List<FindingMergeRecord>();
        var deduped = FindingDeduplicator.Deduplicate(FindingDeduplicator.CollapseSameFileDuplicates(comments, merges), merges);
        return Task.FromResult(new FindingDeduplicationResult(deduped, merges));
    }
}
