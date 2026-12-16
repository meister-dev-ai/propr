// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Writes the deduplication and publication events of the posting protocol of a review: what the provider
///     adapter posted, suppressed and failed to post, and what the publication policy held back.
/// </summary>
public sealed class ReviewPostingProtocol(IProtocolRecorder protocolRecorder)
{
    /// <summary>
    ///     Records the counts of a posting pass, one event for each thread the provider refused, and the degraded mode
    ///     of the duplicate protection when it ran degraded.
    /// </summary>
    public async Task RecordPostingDiagnosticsAsync(
        Guid protocolId,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        CancellationToken ct)
    {
        var summaryDetails = JsonSerializer.Serialize(
            new
            {
                candidateCount = diagnostics.CandidateCount,
                postedCount = diagnostics.PostedCount,
                placedInSummaryCount = diagnostics.PlacedInSummaryCount,
                suppressedCount = diagnostics.SuppressedCount,
                failedCount = diagnostics.FailedCount,
                suppressionReasons = diagnostics.SuppressionReasons,
                consideredOpenThreads = diagnostics.ConsideredOpenThreads,
                consideredResolvedThreads = diagnostics.ConsideredResolvedThreads,
                usedFallbackChecks = diagnostics.UsedFallbackChecks,
                carriedForwardCandidatesSkipped = diagnostics.CarriedForwardCandidatesSkipped,
            });

        await protocolRecorder.RecordDedupEventAsync(protocolId, "dedup_summary", summaryDetails, null, ct);

        await this.RecordPostingFailuresAsync(protocolId, diagnostics, ct);

        if (!diagnostics.IsDegraded)
        {
            return;
        }

        var degradedModeDetails = JsonSerializer.Serialize(
            new
            {
                cause = diagnostics.DegradedCause ?? "Duplicate protection ran in degraded mode.",
                degradedComponents = diagnostics.DegradedComponents,
                fallbackChecks = diagnostics.FallbackChecks,
                affectedCandidateCount = diagnostics.AffectedCandidateCount,
                reviewContinued = true,
            });

        await protocolRecorder.RecordDedupEventAsync(protocolId, "dedup_degraded_mode", degradedModeDetails, null, ct);
    }

    /// <summary>
    ///     Records each finding the pass withheld, with what it matched and how closely.
    /// </summary>
    /// <remarks>
    ///     A suppressed duplicate is kept and not dropped, so it has to be visible somewhere. The counts in the summary
    ///     event say how many were withheld; this event says which ones and on what evidence, so a badly chosen
    ///     similarity threshold can be detected after the fact.
    ///     <para>
    ///         The poster stamps the ordinal it saw, which indexes the published list. Everything that later joins to
    ///         a finding, the persisted result and the insight records alike, indexes the unfiltered list.
    ///         <paramref name="publishedToPersistedOrdinal" /> maps each position in the published list to its position
    ///         in the persisted result, so the recorded ordinals index the persisted result.
    ///     </para>
    /// </remarks>
    public async Task RecordSuppressedFindingsAsync(
        Guid protocolId,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        IReadOnlyList<int> publishedToPersistedOrdinal,
        CancellationToken ct)
    {
        if (diagnostics.SuppressedFindings.Count == 0 && diagnostics.PostedFindingNearMisses.Count == 0)
        {
            return;
        }

        var details = JsonSerializer.Serialize(
            new
            {
                suppressedCount = diagnostics.SuppressedFindings.Count,

                // The findings that came closest without being withheld, so the threshold can be judged from
                // both sides of the line and not only from the decisions it produced.
                nearMissCount = diagnostics.PostedFindingNearMisses.Count,
                nearMisses = diagnostics.PostedFindingNearMisses.Select(finding => new
                    {
                        ordinal = finding.Ordinal >= 0 && finding.Ordinal < publishedToPersistedOrdinal.Count
                            ? publishedToPersistedOrdinal[finding.Ordinal]
                            : finding.Ordinal,
                        filePath = finding.FilePath,
                        lineNumber = finding.LineNumber,
                        matchedProviderThreadId = finding.MatchedProviderThreadId,
                        matchScore = finding.MatchScore,
                    })
                    .ToList(),
                findings = diagnostics.SuppressedFindings.Select(finding => new
                    {
                        ordinal = finding.Ordinal >= 0 && finding.Ordinal < publishedToPersistedOrdinal.Count
                            ? publishedToPersistedOrdinal[finding.Ordinal]
                            : finding.Ordinal,
                        filePath = finding.FilePath,
                        lineNumber = finding.LineNumber,
                        reasonCode = finding.ReasonCode,
                        matchedProviderThreadId = finding.MatchedProviderThreadId,
                        matchScore = finding.MatchScore,
                    })
                    .ToList(),
            });

        await protocolRecorder.RecordDedupEventAsync(protocolId, "dedup_suppressed_findings", details, null, ct);
    }

    /// <summary>Records the findings that the publication policy kept off the pull request, counted by reason.</summary>
    internal async Task RecordWithheldFindingsAsync(
        Guid protocolId,
        AppliedReviewPublicationPolicy policy,
        CancellationToken ct)
    {
        // Also recorded when nothing was withheld but findings reached publication unclassified. In that case the
        // out-of-scope rule fails silently: it holds nothing back, which cannot be told apart from a pull request
        // that had nothing out of scope unless the unjudged findings are counted somewhere.
        if (!policy.AnythingWithheld && policy.ListedInSummary == 0 && policy.PublishedWithoutScopeClassification == 0
            && policy.RestatementsNotPosted == 0)
        {
            return;
        }

        var details = JsonSerializer.Serialize(
            new
            {
                withheldCount = policy.WithheldTotal,
                belowMinimumSeverity = policy.WithheldBelowMinimumSeverity,
                belowMinimumRisk = policy.WithheldBelowMinimumRisk,
                findingType = policy.WithheldFindingType,
                outsideChangedLines = policy.WithheldOutsideChangedLines,
                aboveLimit = policy.WithheldAboveLimit,
                listedInSummary = policy.ListedInSummary,
                publishedWithoutScopeClassification = policy.PublishedWithoutScopeClassification,
                restatementsNotPosted = policy.RestatementsNotPosted,
            });

        await protocolRecorder.RecordPublicationEventAsync(
            protocolId,
            "publication_withheld_findings",
            details,
            null,
            ct);
    }

    private async Task RecordPostingFailuresAsync(
        Guid protocolId,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        CancellationToken ct)
    {
        foreach (var failure in diagnostics.PostingFailures)
        {
            var failureDetails = JsonSerializer.Serialize(
                new
                {
                    threadKind = failure.ThreadKind,
                    filePath = failure.FilePath,
                    line = failure.Line,
                });

            await protocolRecorder.RecordPublicationEventAsync(
                protocolId,
                "publication_thread_post_failed",
                failureDetails,
                failure.Error,
                ct);
        }
    }
}
