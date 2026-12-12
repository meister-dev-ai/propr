// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>
///     Resolves the latest observed commit for a tracked ProCursor branch.
/// </summary>
public interface IProCursorTrackedBranchChangeDetector
{
    /// <summary>
    ///     Returns the latest branch-head commit SHA for the configured source branch, or <see langword="null" /> when
    ///     unavailable.
    /// </summary>
    Task<string?> GetLatestCommitShaAsync(
        ProCursorKnowledgeSource source,
        ProCursorTrackedBranch trackedBranch,
        CancellationToken ct = default);
}
