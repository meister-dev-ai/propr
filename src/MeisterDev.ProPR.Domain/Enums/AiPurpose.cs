// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json.Serialization;

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>
///     Product-owned AI purposes that resolve to configured models.
/// </summary>
public enum AiPurpose
{
    /// <summary>Default review generation.</summary>
    ReviewDefault = 0,

    /// <summary>Diff-based ProRV relevance prefiltering for focused review guidance.</summary>
    [JsonStringEnumMemberName("proRvPrefilter")]
    ProRVPrefilter = 1,

    /// <summary>Low-effort per-file review generation.</summary>
    ReviewLowEffort = 2,

    /// <summary>Medium-effort per-file review generation.</summary>
    ReviewMediumEffort = 3,

    /// <summary>High-effort per-file review and synthesis generation.</summary>
    ReviewHighEffort = 4,

    /// <summary>Thread-memory reconsideration chat calls.</summary>
    MemoryReconsideration = 5,

    /// <summary>Default embedding generation.</summary>
    EmbeddingDefault = 6,

    /// <summary>Cheap per-file complexity-triage classification (replaces the size-based heuristic).</summary>
    ReviewTriage = 7,

    /// <summary>Evidence-gathering verification of a candidate finding before publication.</summary>
    ReviewVerification = 8,

    /// <summary>
    ///     Post-hoc classification of an already-published finding for quality analytics: its type, the level
    ///     of code it concerns, and whether the code in question is absent, wrong, or unnecessary. Runs off
    ///     the review path and never influences review output.
    /// </summary>
    InsightsClassification = 9,
}
