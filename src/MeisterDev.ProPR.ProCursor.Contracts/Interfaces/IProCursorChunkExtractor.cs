// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>
///     Extracts text chunks from one materialized ProCursor source state for persistence and retrieval.
/// </summary>
public interface IProCursorChunkExtractor
{
    /// <summary>Extracts the searchable chunk set from the materialized source.</summary>
    Task<IReadOnlyList<ProCursorExtractedChunk>> ExtractAsync(
        ProCursorKnowledgeSource source,
        ProCursorMaterializedSource materializedSource,
        CancellationToken ct = default);
}
