// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Runs the file reviews of a job within the time the tenant allows for a review, and releases the workspace of the
///     review when they end.
/// </summary>
public sealed class ReviewFileDispatch(
    IReviewTimeLimitReader timeLimits,
    IFileByFileReviewOrchestrator fileByFileReviewOrchestrator)
{
    /// <summary>Starts the time limit of the review, runs the file reviews and disposes the workspace of the context.</summary>
    public async Task<ReviewResult> ReviewAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext systemContext,
        IChatClient chatClient,
        CancellationToken ct)
    {
        try
        {
            // Read here, at the start of the scan, and not when the job was claimed: the store measures the time
            // left against the start of processing it stamped, so the preparation before this point is already
            // counted against the tenant's maximum review duration.
            systemContext.TimeLimit = ReviewTimeLimit.Start(await timeLimits.ReadAsync(job.Id, ct));

            return await fileByFileReviewOrchestrator.ReviewAsync(job, pr, systemContext, ct, chatClient);
        }
        finally
        {
            if (systemContext.ReviewWorkspace is not null)
            {
                await systemContext.ReviewWorkspace.DisposeAsync();
                systemContext.ReviewWorkspace = null;
            }
        }
    }
}
