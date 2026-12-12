// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     Run-level token-usage totals and breakdowns.
/// </summary>
public sealed record EvaluationTokenUsage(
    long TotalInputTokens,
    long TotalOutputTokens,
    IReadOnlyList<EvaluationTokenUsageBreakdown> ByModel,
    IReadOnlyList<EvaluationTokenUsageBreakdown> ByConnectionCategory,
    long TotalCachedInputTokens = 0,
    long TotalEffectiveInputTokens = 0,
    long TotalToolReplayTokens = 0,
    int FinalizationCallCount = 0,
    long TotalCacheWriteTokens = 0,
    long TotalReasoningTokens = 0);

/// <summary>
///     One token-usage breakdown bucket.
/// </summary>
public sealed record EvaluationTokenUsageBreakdown(
    string Key,
    long TotalInputTokens,
    long TotalOutputTokens);
