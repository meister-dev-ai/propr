// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>Captures lightweight telemetry for one Reviewing pipeline stage execution.</summary>
public sealed record ReviewStageTelemetry(
    string StageId,
    string Status,
    long? InputTokens = null,
    long? OutputTokens = null,
    int? AiCalls = null,
    int? ToolCalls = null);
