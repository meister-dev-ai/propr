// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     Summary posting decision for a single publication pass.
/// </summary>
public sealed record SummaryPublicationState(
    string SummaryText,
    bool HasExistingBotSummary,
    bool IsIncrementalRun,
    bool ShouldPublishSummary,
    IReadOnlyList<string> CarriedForwardFilePaths);
