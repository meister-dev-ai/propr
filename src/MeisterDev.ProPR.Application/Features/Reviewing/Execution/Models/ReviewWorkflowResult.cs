// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     Captures the final output and structured protocol evidence of one workflow execution.
/// </summary>
public sealed record ReviewWorkflowResult(
    ReviewJob Job,
    ReviewResult FinalResult,
    IReadOnlyList<ReviewJobProtocolDto> Protocols,
    IReadOnlyList<BoundaryIssueReport>? BoundaryIssues = null,
    IReadOnlyList<MergedCandidateFinding>? MergedCandidateFindings = null)
{
    /// <summary>
    ///     Merged candidate findings for this review workflow result. Returns an empty list if no merged findings are available.
    /// </summary>
    public IReadOnlyList<MergedCandidateFinding> MergedCandidateFindingsOrEmpty => this.MergedCandidateFindings ?? [];
}
