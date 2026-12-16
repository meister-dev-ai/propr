// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Records a revision that a review job finished with: the review watermark of the pull request, the deletion of a
///     job that had nothing to review, and the diffs of a completed increment in the review archive.
/// </summary>
public sealed partial class ReviewedRevisionRecorder(
    IReviewPrScanWatermarkStore watermarks,
    ISkippedReviewJobStore skippedJobs,
    IClientScmConnectionRepository scmConnectionRepository,
    IReviewArchiveIngestionService reviewArchiveIngestionService,
    ILogger<ReviewedRevisionRecorder> logger)
{
    /// <summary>
    ///     Records the revision this review examined, and nothing else. The per-thread counters belong to the thread pass,
    ///     which answers and resolves threads. A failed write is logged and the job continues.
    /// </summary>
    public async Task SaveWatermarkAsync(ReviewJob job, CancellationToken ct)
    {
        try
        {
            var iterationKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);
            await watermarks.SetReviewWatermarkAsync(
                job.ClientId,
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                iterationKey,
                ct);
        }
        catch (Exception ex)
        {
            LogScanSaveFailed(logger, job.Id, ex);
        }
    }

    /// <summary>Deletes a job whose review found nothing to do and moves the review watermark to its revision.</summary>
    /// <remarks>
    ///     The delete compares the stored status, and the watermark moves only when the delete took place. A job that a
    ///     user stopped on another instance before this one saw the stop keeps its row and leaves the watermark where it
    ///     was, as a stop that the lease heartbeat reports does. The store deletes the job and saves the watermark in one
    ///     transaction, so a crawl never finds the job gone and the watermark not yet moved.
    /// </remarks>
    public async Task DeleteSkippedJobAsync(ReviewJob job, CancellationToken ct)
    {
        var revisionKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);
        if (!await skippedJobs.DeleteAndSaveReviewWatermarkAsync(job, revisionKey, ct))
        {
            LogSkippedJobKept(logger, job.Id);
        }
    }

    /// <summary>
    ///     Stores the per-file unified diffs of a completed increment in the review archive, when the connection that
    ///     produced the pull request opted in to diff retention.
    /// </summary>
    /// <remarks>
    ///     This runs after the review is complete and decided. It never alters review behaviour, deduplication, memory or
    ///     the scope snapshot. The diffs are already on the fetched pull request, so no provider call is made, and with
    ///     retention off no diff is built. A failure is logged and the job continues.
    /// </remarks>
    public async Task RetainIncrementDiffsAsync(ReviewJob job, PullRequest pr, CancellationToken ct)
    {
        try
        {
            var host = job.ProviderHost;
            var connections = await scmConnectionRepository.GetByClientIdAsync(job.ClientId, ct);
            var connection = RetentionConnectionResolver.Resolve(connections, host.Provider, host.HostBaseUrl);
            if (connection is null || !connection.StoreDiffs)
            {
                return;
            }

            var revisionKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);

            var fileDiffs = pr.ChangedFiles
                .Select(changedFile => new ReviewIncrementFileDiff(
                    changedFile.Path,
                    MapRetainedChangeType(changedFile.ChangeType),
                    changedFile.IsBinary,
                    changedFile.IsBinary ? string.Empty : changedFile.UnifiedDiff))
                .ToList();

            var evt = new ReviewIncrementCompletedEvent(
                job.ClientId,
                connection.Id,
                job.RepositoryId,
                job.PullRequestId,
                revisionKey,
                pr.Status.ToString(),
                DateTimeOffset.UtcNow,
                fileDiffs);

            await reviewArchiveIngestionService.HandleReviewIncrementDiffsAsync(evt, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Diff retention ingestion failed for PR {PullRequestId}; continuing without archiving.",
                job.PullRequestId);
        }
    }

    private static string MapRetainedChangeType(ChangeType changeType)
    {
        return changeType switch
        {
            ChangeType.Add => "Added",
            ChangeType.Edit => "Modified",
            ChangeType.Delete => "Deleted",
            ChangeType.Rename => "Renamed",
            _ => "Unknown",
        };
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to save ReviewPrScan for job {JobId} — processing continues")]
    private static partial void LogScanSaveFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Did not delete job {JobId} after its review found nothing to do: the job no longer exists, or its stored status records a stop, a cancellation, a supersede or a refused admission. The review watermark stays where it was")]
    private static partial void LogSkippedJobKept(ILogger logger, Guid jobId);
}
