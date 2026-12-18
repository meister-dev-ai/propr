// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;

namespace MeisterDev.ProPR.ReviewCore;

/// <summary>
///     Answers questions about the repository and its symbols beyond the files of the pull request. Without it, the model
///     of a review gets no knowledge tools.
/// </summary>
public interface IReviewKnowledgeSource
{
    /// <summary>Answers a question about the repository.</summary>
    /// <param name="request">The question.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProCursorKnowledgeAnswerDto> AskKnowledgeAsync(ProCursorKnowledgeQueryRequest request, CancellationToken ct);

    /// <summary>Describes a symbol of the repository.</summary>
    /// <param name="request">The symbol.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProCursorSymbolInsightDto> GetSymbolInsightAsync(ProCursorSymbolQueryRequest request, CancellationToken ct);
}
