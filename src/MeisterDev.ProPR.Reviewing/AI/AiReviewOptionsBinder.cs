// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.ProPR.Application.AI;
using System.Globalization;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Configuration;

namespace MeisterDev.ProPR.Infrastructure.AI;

/// <summary>
///     Binds the review options from environment variables.
///     <para>
///         Shared by every host that runs a review, because the values decide how the pipeline behaves: how
///         many iterations a file gets, what a finding must clear to be kept, and which tools exist. Two
///         hosts binding them separately would drift, and a review would mean one thing in the control
///         plane and another on a runner without either side saying so.
///     </para>
/// </summary>
public static class AiReviewOptionsBinder
{
    /// <summary>Applies the configured values over the defaults already on <paramref name="opts" />.</summary>
    /// <param name="opts">The options to fill.</param>
    /// <param name="configuration">Where the values are read from.</param>
    public static void Bind(AiReviewOptions opts, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(configuration);

        opts.MaxIterations = TryGetInt(configuration, "AI_MAX_REVIEW_ITERATIONS") ?? opts.MaxIterations;
        opts.FileBatchLines = TryGetInt(configuration, "AI_FILE_BATCH_LINES") ?? opts.FileBatchLines;
        opts.ConfidenceThreshold = TryGetInt(configuration, "AI_CONFIDENCE_THRESHOLD") ?? opts.ConfidenceThreshold;
        opts.MaxFileSizeBytes = TryGetInt(configuration, "AI_MAX_FILE_SIZE_BYTES") ?? opts.MaxFileSizeBytes;
        opts.MaxFileReviewConcurrency = TryGetInt(configuration, "AI_MAX_FILE_REVIEW_CONCURRENCY") ?? opts.MaxFileReviewConcurrency;
        opts.MaxFileReviewRetries = TryGetInt(configuration, "AI_MAX_FILE_REVIEW_RETRIES") ?? opts.MaxFileReviewRetries;
        opts.MaxRateLimitRetries = TryGetInt(configuration, "AI_MAX_RATE_LIMIT_RETRIES") ?? opts.MaxRateLimitRetries;
        opts.MaxBackoffSeconds = TryGetInt(configuration, "AI_MAX_BACKOFF_SECONDS") ?? opts.MaxBackoffSeconds;
        opts.MaxIterationsLow = TryGetInt(configuration, "AI_MAX_ITERATIONS_LOW") ?? opts.MaxIterationsLow;
        opts.MaxIterationsMedium = TryGetInt(configuration, "AI_MAX_ITERATIONS_MEDIUM") ?? opts.MaxIterationsMedium;
        opts.MaxIterationsHigh = TryGetInt(configuration, "AI_MAX_ITERATIONS_HIGH") ?? opts.MaxIterationsHigh;
        opts.EvidenceJudgeMaxOutputTokens = TryGetInt(configuration, "AI_EVIDENCE_JUDGE_MAX_OUTPUT_TOKENS") ?? opts.EvidenceJudgeMaxOutputTokens;
        opts.EvidenceJudgeRetryMaxOutputTokens =
            TryGetInt(configuration, "AI_EVIDENCE_JUDGE_RETRY_MAX_OUTPUT_TOKENS") ?? opts.EvidenceJudgeRetryMaxOutputTokens;
        opts.VerificationReasoningLevel = VerificationLevel(configuration) ?? opts.VerificationReasoningLevel;
        opts.ConfidenceFloorError = TryGetInt(configuration, "AI_CONFIDENCE_FLOOR_ERROR") ?? opts.ConfidenceFloorError;
        opts.ConfidenceFloorWarning = TryGetInt(configuration, "AI_CONFIDENCE_FLOOR_WARNING") ?? opts.ConfidenceFloorWarning;
        opts.QualityFilterThreshold = TryGetInt(configuration, "AI_QUALITY_FILTER_THRESHOLD") ?? opts.QualityFilterThreshold;
        opts.MemoryTopN = TryGetInt(configuration, "AI_MEMORY_TOP_N") ?? opts.MemoryTopN;
        opts.MemoryMinSimilarity = TryGetFloat(configuration, "AI_MEMORY_MIN_SIMILARITY") ?? opts.MemoryMinSimilarity;
        opts.MemoryEmbeddingDimensions = TryGetInt(configuration, "AI_MEMORY_EMBEDDING_DIMENSIONS") ?? opts.MemoryEmbeddingDimensions;
        opts.PostedFindingMinSimilarity =
            TryGetFloat(configuration, "AI_POSTED_FINDING_MIN_SIMILARITY") ?? opts.PostedFindingMinSimilarity;

        // Structural boundary resolution (feature 070).
        opts.EnableStructuralBoundaryResolution =
            TryGetBool(configuration, "AI_ENABLE_STRUCTURAL_BOUNDARY_RESOLUTION") ?? opts.EnableStructuralBoundaryResolution;
        opts.StructuralParseTimeoutMs = TryGetInt(configuration, "AI_STRUCTURAL_PARSE_TIMEOUT_MS") ?? opts.StructuralParseTimeoutMs;
        opts.MaxStructuralParseBytes = TryGetInt(configuration, "AI_MAX_STRUCTURAL_PARSE_BYTES") ?? opts.MaxStructuralParseBytes;

        // Cross-file structural reference surface.
        opts.EnableStructuralReferenceTools =
            TryGetBool(configuration, "AI_ENABLE_STRUCTURAL_REFERENCE_TOOLS") ?? opts.EnableStructuralReferenceTools;
        opts.MaxReferenceCandidateFiles = TryGetInt(configuration, "AI_MAX_REFERENCE_CANDIDATE_FILES") ?? opts.MaxReferenceCandidateFiles;
        opts.MaxReferenceResults = TryGetInt(configuration, "AI_MAX_REFERENCE_RESULTS") ?? opts.MaxReferenceResults;
        opts.MaxReferenceResultChars = TryGetInt(configuration, "AI_MAX_REFERENCE_RESULT_CHARS") ?? opts.MaxReferenceResultChars;
        opts.ReferenceResolutionTimeoutMs = TryGetInt(configuration, "AI_REFERENCE_RESOLUTION_TIMEOUT_MS") ?? opts.ReferenceResolutionTimeoutMs;

        // Cross-compaction tool-evidence retention (experimental; A/B only).
        opts.EnableRetainedToolEvidence =
            TryGetBool(configuration, "AI_ENABLE_RETAINED_TOOL_EVIDENCE") ?? opts.EnableRetainedToolEvidence;
        opts.EnableAcceptanceForecast =
            TryGetBool(configuration, "AI_ACCEPTANCE_FORECAST") ?? opts.EnableAcceptanceForecast;
        opts.EnableRootCauseGrouping =
            TryGetBool(configuration, "AI_ROOT_CAUSE_GROUPING") ?? opts.EnableRootCauseGrouping;

        // Reasoning capture into recorded assistant-turn output (on by default; data-retention gate). A tenant
        // can override this per job; see the reasoning-capture policy on the tenant.
        opts.CaptureReasoningInProtocol =
            TryGetBool(configuration, "AI_CAPTURE_REASONING_IN_PROTOCOL") ?? opts.CaptureReasoningInProtocol;

        // Linked work items / issues in the review context.
        opts.MaxLinkedItemsInContext = TryGetInt(configuration, "AI_MAX_LINKED_ITEMS_IN_CONTEXT") ?? opts.MaxLinkedItemsInContext;
        opts.MaxLinkedItemDescriptionChars = TryGetInt(configuration, "AI_MAX_LINKED_ITEM_DESCRIPTION_CHARS") ?? opts.MaxLinkedItemDescriptionChars;
        opts.EnableLinkedItemTools = TryGetBool(configuration, "AI_ENABLE_LINKED_ITEM_TOOLS") ?? opts.EnableLinkedItemTools;
        opts.MaxLinkedItemToolCalls = TryGetInt(configuration, "AI_MAX_LINKED_ITEM_TOOL_CALLS") ?? opts.MaxLinkedItemToolCalls;
        opts.MaxLinkedItemToolResultChars = TryGetInt(configuration, "AI_MAX_LINKED_ITEM_TOOL_RESULT_CHARS") ?? opts.MaxLinkedItemToolResultChars;
        opts.LinkedItemToolTimeoutMs = TryGetInt(configuration, "AI_LINKED_ITEM_TOOL_TIMEOUT_MS") ?? opts.LinkedItemToolTimeoutMs;
    }

    /// <summary>
    ///     The level the evidence judge and both contradiction checks request, or null for their own defaults. A value
    ///     that is not a level name leaves them on their defaults.
    /// </summary>
    /// <remarks>
    ///     <c>AI_VERIFICATION_REASONING_LEVEL</c> takes any level name, <c>none</c> included. The former setting
    ///     <c>AI_VERIFICATION_REASONING_EFFORT</c> is read when the new one is not set. Its value <c>none</c> was the
    ///     documented default and meant that the judge and the checks keep their own defaults, so it reads as not set,
    ///     and an installation that wrote the default out keeps the judge at <c>low</c>.
    /// </remarks>
    /// <param name="configuration">The configuration to read.</param>
    private static string? VerificationLevel(IConfiguration configuration)
    {
        var level = ReasoningLevelSelection.Normalize(configuration["AI_VERIFICATION_REASONING_LEVEL"]);
        if (level is null)
        {
            level = ReasoningLevelSelection.Normalize(configuration["AI_VERIFICATION_REASONING_EFFORT"]);
            if (level == "none")
            {
                return null;
            }
        }

        return level is not null && ProviderReasoningLevels.IsValidName(level) ? level : null;
    }

    private static int? TryGetInt(IConfiguration configuration, string key)
    {
        return int.TryParse(configuration[key], out var value) ? value : null;
    }

    private static float? TryGetFloat(IConfiguration configuration, string key)
    {
        return float.TryParse(configuration[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static T? TryGetEnum<T>(IConfiguration configuration, string key)
        where T : struct, Enum
    {
        return Enum.TryParse<T>(configuration[key], ignoreCase: true, out var value) && Enum.IsDefined(value) ? value : null;
    }

    private static bool? TryGetBool(IConfiguration configuration, string key)
    {
        return bool.TryParse(configuration[key], out var value) ? value : null;
    }
}
