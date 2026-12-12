// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json.Serialization;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.DTOs.ProCursor;

/// <summary>
///     Request used to ask a reviewer-facing ProCursor knowledge question.
/// </summary>
public sealed record ProCursorKnowledgeQueryRequest(
    Guid ClientId,
    string Question,
    IReadOnlyList<Guid>? KnowledgeSourceIds = null,
    ProCursorRepositoryContextDto? RepositoryContext = null,
    int? MaxResults = null);

/// <summary>
///     Optional repository context used to bias a knowledge query.
/// </summary>
public sealed record ProCursorRepositoryContextDto(
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string Branch);

/// <summary>
///     Response returned from a ProCursor knowledge query.
/// </summary>
/// <param name="Status">The state of the answer.</param>
/// <param name="Results">The matches, with the best one first.</param>
/// <param name="NoResultReason">Why the answer has no match, or null.</param>
/// <param name="SkippedSourceIds">
///     The eligible sources that the query left out, because they have no ready index or because the query reached its limit
///     of sources. Null when the query searched every eligible source.
/// </param>
public sealed record ProCursorKnowledgeAnswerDto(
    string Status,
    IReadOnlyList<ProCursorKnowledgeAnswerMatchDto> Results,
    string? NoResultReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<Guid>? SkippedSourceIds = null);

/// <summary>
///     One sourced match returned from a ProCursor knowledge query.
/// </summary>
public sealed record ProCursorKnowledgeAnswerMatchDto(
    Guid SourceId,
    ProCursorSourceKind SourceKind,
    Guid SnapshotId,
    string Branch,
    string CommitSha,
    string ContentPath,
    string? Title,
    string Excerpt,
    string MatchKind,
    double Score,
    string FreshnessStatus);
