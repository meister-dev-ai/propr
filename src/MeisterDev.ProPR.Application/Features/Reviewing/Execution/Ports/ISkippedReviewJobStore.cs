// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

/// <summary>
///     Ends a review job that found nothing to review: it deletes the job and moves the review watermark of its pull
///     request in one transaction.
/// </summary>
/// <remarks>
///     A crawl that runs between two separate writes would find neither the job nor the watermark and queue the same
///     revision again. The same happens after a shutdown between the two writes. One transaction makes both writes visible
///     together.
/// </remarks>
public interface ISkippedReviewJobStore
{
    /// <summary>
    ///     Deletes the job unless its stored status is stopped, cancelled, superseded or refused admission, and saves
    ///     <paramref name="revisionKey" /> as the review watermark of its pull request in the same transaction. A job that
    ///     the delete keeps leaves the watermark where it was.
    /// </summary>
    /// <param name="job">The review job that found nothing to review.</param>
    /// <param name="revisionKey">The stored revision key that the review examined.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the store deleted the job and saved the watermark.</returns>
    Task<bool> DeleteAndSaveReviewWatermarkAsync(ReviewJob job, string revisionKey, CancellationToken ct = default);
}
