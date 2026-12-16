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

    [LoggerMessage(Level = LogLevel.Information, Message = "The execution authority stopped review job {JobId}: {StopMessage}")]
    private static partial void LogExecutionStopped(ILogger logger, Guid jobId, string stopMessage);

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
        Level = LogLevel.Trace,
        Message = "Skipping review for job {JobId} PR#{PrId} — no new commits or replies")]
    private static partial void LogSkippedNoChange(ILogger logger, Guid jobId, int prId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Skipping review for job {JobId} PR#{PrId} — AI returned empty review")]
    private static partial void LogSkippedEmptyReview(ILogger logger, Guid jobId, int prId);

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
        Level = LogLevel.Information,
        Message = "Review job {JobId} was cancelled externally before file review — exiting without AI calls")]
    private static partial void LogJobCancelledBeforeFileReview(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Review job {JobId} was cancelled externally after file review — discarding result; no comment posted")]
    private static partial void LogJobCancelledAfterFileReview(ILogger logger, Guid jobId);
}
