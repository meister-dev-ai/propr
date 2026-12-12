// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Services;

public sealed partial class ReviewOrchestrationService
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Review job {JobId} failed partially ({FailedCount}/{TotalCount} files failed) — re-queuing for retry")]
    private static partial void LogPartialReviewFailure(ILogger logger, Guid jobId, int failedCount, int totalCount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Review job {JobId} reviewed no file in its last attempt ({FailedCount} file reviews failed); failing it without publishing")]
    private static partial void LogNoFileReviewed(ILogger logger, Guid jobId, int failedCount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Review job {JobId} reached the {Scope} hard budget cap of {ThresholdUsd} USD (spent {SpentUsd} USD) — stopping and marking budget-exceeded")]
    private static partial void LogBudgetHardCapReached(ILogger logger, Guid jobId, BudgetScopeKind? scope, decimal? thresholdUsd, decimal? spentUsd);

    [LoggerMessage(Level = LogLevel.Information, Message = "The execution authority stopped review job {JobId}: {StopMessage}")]
    private static partial void LogExecutionStopped(ILogger logger, Guid jobId, string stopMessage);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Reviewer identity not configured for client {ClientId} — failing job {JobId}")]
    private static partial void LogReviewerIdentityMissing(ILogger logger, Guid clientId, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "No active AI connection configured for client {ClientId} — failing job {JobId}")]
    private static partial void LogNoAiConnectionConfigured(ILogger logger, Guid clientId, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The review runtime could not be resolved for client {ClientId} — failing job {JobId}")]
    private static partial void LogReviewRuntimeUnresolved(ILogger logger, Guid clientId, Guid jobId, Exception ex);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Starting review for job {JobId} PR#{PrId}")]
    private static partial void LogReviewStarted(ILogger logger, Guid jobId, int prId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PR #{PrId} is no longer active (status: {Status}) — failing job {JobId}")]
    private static partial void LogPrNoLongerActive(ILogger logger, int prId, PrStatus status, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Trace,
        Message = "Skipping review for job {JobId} PR#{PrId} — no new commits or replies")]
    private static partial void LogSkippedNoChange(ILogger logger, Guid jobId, int prId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Skipping review for job {JobId} PR#{PrId} — AI returned empty review")]
    private static partial void LogSkippedEmptyReview(ILogger logger, Guid jobId, int prId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Completed review for job {JobId}")]
    private static partial void LogReviewCompleted(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to save ReviewPrScan for job {JobId} — processing continues")]
    private static partial void LogScanSaveFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to begin protocol recording for job {JobId} — review continues without tracing")]
    private static partial void LogProtocolBeginFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Abandoned publication for job {JobId}: the job is no longer processing, so its review was not posted")]
    private static partial void LogPublicationAbandoned(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Did not delete job {JobId} after its review found nothing to do: the job no longer exists, or its stored status records a stop, a cancellation, a supersede or a refused admission. The review watermark stays where it was")]
    private static partial void LogSkippedJobKept(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Stopped publication for job {JobId} before the next write to the provider: its stored status is {Status}")]
    private static partial void LogPublicationStopped(ILogger logger, Guid jobId, JobStatus status);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Did not complete job {JobId}: the job was stopped before its completion. Its stored status records a stop, a cancellation, a supersede or a refused admission, or the job no longer exists. The job keeps its stored status, and the comments that its publication posted stay on the pull request")]
    private static partial void LogStoppedBeforeCompletion(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Could not read the stored status of job {JobId} before a write to the provider; the write goes ahead")]
    private static partial void LogPublicationStopCheckFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Did not move the review watermark for job {JobId}: the store did not complete the job")]
    private static partial void LogWatermarkKeptForUncompletedJob(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Review failed for job {JobId}")]
    private static partial void LogReviewFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Review of job {JobId} stopped before it completed: a user stopped the job, or its processing was cancelled.")]
    private static partial void LogReviewCancelled(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Recording posted-comment provenance failed for job {JobId} — publishing is unaffected")]
    private static partial void LogPostedCommentOriginRecordingFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Indexing the findings posted by job {JobId} failed; a later increment may repeat them")]
    private static partial void LogPostedFindingIndexingFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Auto-resolve is configured but provider {Provider} has no thread-resolution adapter — nothing auto-resolved for job {JobId}")]
    private static partial void LogAutoResolveUnsupported(ILogger logger, ScmProvider provider, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to auto-resolve posted thread {ThreadId} for job {JobId} — publishing is unaffected")]
    private static partial void LogAutoResolveThreadFailed(ILogger logger, string threadId, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "PR #{PrId} was abandoned — cancelling review job {JobId} instead of failing it")]
    private static partial void LogPrAbandonedCancellingJob(ILogger logger, int prId, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Review job {JobId} was cancelled externally before file review — exiting without AI calls")]
    private static partial void LogJobCancelledBeforeFileReview(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Review job {JobId} was cancelled externally after file review — discarding result; no comment posted")]
    private static partial void LogJobCancelledAfterFileReview(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Recording the pull request author for job {JobId} failed — the review is unaffected and the "
                  + "job carries no author")]
    private static partial void LogPullRequestAuthorNotRecorded(ILogger logger, Guid jobId, Exception ex);
}
