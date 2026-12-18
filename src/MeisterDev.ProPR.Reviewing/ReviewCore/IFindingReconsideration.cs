// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.ReviewCore;

/// <summary>
///     Checks the findings of a file once more, for example against earlier discussions of the same code. Without it, the
///     review keeps the findings of a file as the verification left them.
/// </summary>
public interface IFindingReconsideration
{
    /// <summary>Returns the findings of a file after the check.</summary>
    /// <param name="job">The review.</param>
    /// <param name="filePath">The path of the file.</param>
    /// <param name="changeExcerpt">The diff of the file, when there is one.</param>
    /// <param name="result">The findings of the file.</param>
    /// <param name="protocolId">The trace of the file review.</param>
    /// <param name="temperature">The temperature of the file review, when it sets one.</param>
    /// <param name="context">The context of the file review.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ReviewResult> ReconsiderAsync(
        ReviewJob job,
        string filePath,
        string? changeExcerpt,
        ReviewResult result,
        Guid? protocolId,
        float? temperature,
        ReviewSystemContext context,
        CancellationToken ct);
}
