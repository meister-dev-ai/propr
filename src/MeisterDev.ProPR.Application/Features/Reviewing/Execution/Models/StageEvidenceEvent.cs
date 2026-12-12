// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     One recorded event within a stage-evidence record.
/// </summary>
public sealed record StageEvidenceEvent(
    ProtocolEventKind Kind,
    string Name,
    DateTimeOffset OccurredAt,
    long? InputTokens,
    long? OutputTokens,
    string? InputSample,
    string? SystemPrompt,
    string? OutputSummary,
    string? Error,
    PromptExperimentEvidence? PromptExperimentEvidence = null,
    long? CachedInputTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null,
    ProtocolToolEvidenceSnapshot? ToolEvidence = null,
    string? FinalizationAttemptKind = null);

/// <summary>
///     Compact token accounting snapshot for bounded or summarized tool evidence.
/// </summary>
public sealed record ProtocolToolEvidenceSnapshot(
    string SourceToolName,
    int OriginalPayloadTokens,
    int BoundedPayloadTokens,
    string Action,
    bool Refreshable);
