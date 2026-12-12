// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>
///     Carries a summary of a per-file review pass.
/// </summary>
/// <param name="Id">Unique identifier of the file result.</param>
/// <param name="FilePath">Path of the file reviewed.</param>
/// <param name="IsComplete">True if the pass completed successfully or was excluded.</param>
/// <param name="IsFailed">True if the pass failed permanently.</param>
/// <param name="IsExcluded">
///     True if the file was not reviewed, because an exclusion pattern matches it or the pull request only moves or
///     renames it without changing its content.
/// </param>
/// <param name="ExclusionReason">
///     The glob pattern that matched this file, or the note that the pull request only moved it, when
///     <paramref name="IsExcluded" /> is true.
/// </param>
/// <param name="PerFileSummary">AI-generated summary for this file pass.</param>
/// <param name="CommentCount">Number of comments produced for this file.</param>
public sealed record ReviewFileResultDto(
    Guid Id,
    string FilePath,
    bool IsComplete,
    bool IsFailed,
    bool IsExcluded,
    string? ExclusionReason,
    string? PerFileSummary,
    int CommentCount);
