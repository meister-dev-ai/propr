// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

/// <summary>
///     Reviewing-owned source of curated invariant facts.
/// </summary>
public interface IReviewInvariantFactProvider
{
    /// <summary>
    ///     Returns invariant facts contributed by this provider.
    /// </summary>
    IReadOnlyList<InvariantFact> GetFacts();
}
