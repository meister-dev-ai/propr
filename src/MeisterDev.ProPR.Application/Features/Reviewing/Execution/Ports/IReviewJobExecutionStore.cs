// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

/// <summary>
///     Reviewing-owned persistence boundary for executing and finalizing review jobs.
/// </summary>
public interface IReviewJobExecutionStore
{
    /// <summary>
    ///     Gets a review job by its identifier.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <returns>The review job if found; otherwise <c>null</c>.</returns>
    ReviewJob? GetById(Guid id);

    /// <summary>
    ///     Reads the stored status of a review job past the change tracker, or null when the job does not exist.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The stored status.</returns>
    Task<JobStatus?> GetStatusAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     The job together with the per-file results already recorded for it. This is what adoption checks
    ///     before writing, so a job that already has rows never gains a second row for the same file.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<ReviewJob?> GetByIdWithFileResultsAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Gets all pending review jobs.
    /// </summary>
    /// <returns>A read-only list of pending review jobs.</returns>
    IReadOnlyList<ReviewJob> GetPendingJobs();

    /// <summary>Returns the number of review jobs currently in the Processing state.</summary>
    Task<int> CountProcessingJobsAsync(CancellationToken ct = default);

    /// <summary>
    ///     Attempts to transition a review job from one status to another.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="from">The current job status.</param>
    /// <param name="to">The target job status.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><c>true</c> if the transition was successful; otherwise <c>false</c>.</returns>
    Task<bool> TryTransitionAsync(Guid id, JobStatus from, JobStatus to, CancellationToken ct = default);

    /// <summary>
    ///     Updates the retry count of a review job.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="retryCount">The new retry count.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task UpdateRetryCountAsync(Guid id, int retryCount, CancellationToken ct = default);

    /// <summary>
    ///     Marks a review job as failed with an error message, unless its stored status is completed, stopped,
    ///     cancelled, superseded or refused admission.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="errorMessage">The error message describing the failure.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetFailedAsync(Guid id, string errorMessage, CancellationToken ct = default);

    /// <summary>
    ///     Deletes a review job that ended without a review, unless its stored status is stopped, cancelled, superseded
    ///     or refused admission.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the job was deleted.</returns>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Stores the result of a review job and marks it completed, unless its stored status is stopped, cancelled,
    ///     superseded or refused admission.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="result">The review result.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    ///     Whether the store completed the job. It returns false for a job in one of these statuses and for a missing job.
    /// </returns>
    Task<bool> SetResultAsync(Guid id, ReviewResult result, CancellationToken ct = default);

    /// <summary>
    ///     Adds a file result to a review job.
    /// </summary>
    /// <param name="result">The review file result to add.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task AddFileResultAsync(ReviewFileResult result, CancellationToken ct = default);

    /// <summary>
    ///     Gets a completed review job with all its file results.
    /// </summary>
    /// <param name="organizationUrl">The organization URL.</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="repositoryId">The repository identifier.</param>
    /// <param name="pullRequestId">The pull request identifier.</param>
    /// <param name="iterationId">The iteration identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The completed review job with file results if found; otherwise <c>null</c>.</returns>
    Task<ReviewJob?> GetCompletedJobWithFileResultsAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        CancellationToken ct = default);

    /// <summary>
    ///     Gets the most-recent completed review job with file results for the supplied stored revision key.
    /// </summary>
    Task<ReviewJob?> GetCompletedJobWithFileResultsByStoredRevisionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string storedRevisionKey,
        CancellationToken ct = default);

    /// <summary>
    ///     Gets the most-recent terminal review job usable as a cross-revision carry-forward baseline: any terminal
    ///     job that is not <paramref name="excludeJobId" /> and whose stored revision key differs from
    ///     <paramref name="currentRevisionKey" />, ranked by usable reviewed-result count then recency.
    /// </summary>
    Task<ReviewJob?> GetLatestReusableTerminalJobAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid excludeJobId,
        string currentRevisionKey,
        CancellationToken ct = default);

    /// <summary>
    ///     Gets the terminal review job with file results for the supplied stored revision key that offers the most
    ///     reusable completed file results.
    /// </summary>
    Task<ReviewJob?> GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string storedRevisionKey,
        CancellationToken ct = default);

    /// <summary>
    ///     Marks a review job as cancelled.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetCancelledAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Marks a review job as stopped by a user. Only a job whose stored status is still active moves; a job that
    ///     completed, failed or ended otherwise keeps its status.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetStoppedAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Marks a review job as stopped by the registered execution authority, recording the authority's text as
    ///     the error message. Only a job whose stored status is still active moves.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="reason">The text the execution authority gave with the stop.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetStoppedAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>
    ///     Marks a review job budget-exceeded because a hard cap was reached mid-review, recording the binding
    ///     scope, cap kind, threshold, and spend as the reason. No-op if the job is already terminal.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="scope">The budget scope whose cap was reached, or null where the refusal named none.</param>
    /// <param name="capKind">
    ///     Whether the soft or the hard cap was reached. A refusal that names no cap is recorded as the hard
    ///     cap, because the kind carries no null of its own.
    /// </param>
    /// <param name="thresholdUsd">The USD threshold that was reached, or null where the refusal named none.</param>
    /// <param name="spentUsd">The scope spend that reached the threshold, or null where the refusal named no cap.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetBudgetExceededAsync(
        Guid id,
        BudgetScopeKind? scope,
        BudgetCapKind capKind,
        decimal? thresholdUsd,
        decimal? spentUsd,
        CancellationToken ct = default);

    /// <summary>
    ///     Marks a queued job budget-held because a cap was already reached at admission, recording the binding
    ///     scope, cap kind, threshold, and spend as the reason. No-op unless the job is currently pending.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="scope">The budget scope whose cap was reached.</param>
    /// <param name="capKind">Whether the soft or the hard cap was reached.</param>
    /// <param name="thresholdUsd">The USD threshold that was reached.</param>
    /// <param name="spentUsd">The scope spend that reached the threshold.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetBudgetHeldAsync(
        Guid id,
        BudgetScopeKind scope,
        BudgetCapKind capKind,
        decimal thresholdUsd,
        decimal spentUsd,
        CancellationToken ct = default);

    /// <summary>
    ///     Holds a queued review job until <paramref name="heldUntil" />, because its pull request has already
    ///     started the number of reviews its client allows within the hour. No-op unless the job is pending.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="heldUntil">When the job becomes admissible again.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetAdmissionHeldAsync(Guid id, DateTimeOffset heldUntil, CancellationToken ct = default);

    /// <summary>
    ///     Ends a review job without a model call, because the pull request exceeded a size bound its client
    ///     set. The reason is stored on the job in the words posted on the pull request. No-op once the job has
    ///     reached a terminal status.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="reason">Why the review was refused, and what the author can do about it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether this call was the one that refused the job.</returns>
    Task<bool> SetAdmissionRefusedAsync(Guid id, string reason, string? policyFingerprint, CancellationToken ct = default);

    /// <summary>
    ///     Ends a review job that no worker or runner has claimed yet, because the execution authority refused it.
    ///     A job in any other status keeps it: a refusal that arrives after another caller claimed the job leaves
    ///     the running review alone.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="reason">The authority's text, which is posted on the pull request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether this call was the one that refused the job.</returns>
    Task<bool> SetQueuedAdmissionRefusedAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>
    ///     Returns every job held by review admission whose wait has passed to the queue, and answers how many
    ///     were returned.
    /// </summary>
    /// <param name="now">The current UTC time.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How many held jobs were returned to the queue.</returns>
    Task<int> ReleaseDueAdmissionHoldsAsync(DateTimeOffset now, CancellationToken ct = default);

    /// <summary>
    ///     Reports the review jobs submitted for one pull request since <paramref name="since" /> for which a
    ///     model call was made, leaving out the job that is asking. The count feeds a bound on the reviews an
    ///     AI performed for that pull request, so a job counts while it is processing, and afterwards in
    ///     whatever status it reached once its token aggregates record a call; a superseded job that spent
    ///     tokens counts too. A job still queued, a job admission refused, a job still held and a job that
    ///     ended before its first model call are left out. The oldest submission time says when the window
    ///     frees up again.
    /// </summary>
    /// <param name="clientId">The client that pays for the reviews.</param>
    /// <param name="organizationUrl">Provider scope path the pull request lives under.</param>
    /// <param name="projectId">Provider project, workspace, or namespace key.</param>
    /// <param name="repositoryId">Provider-native repository identifier.</param>
    /// <param name="pullRequestId">Provider pull request number.</param>
    /// <param name="since">The inclusive start of the window.</param>
    /// <param name="excludeJobId">The asking job, left out of the count.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The submissions for that pull request in the window.</returns>
    Task<ReviewSubmissionWindow> GetSubmissionWindowAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        DateTimeOffset since,
        Guid excludeJobId,
        CancellationToken ct = default);

    /// <summary>
    ///     Updates the AI configuration of a review job.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="connectionId">The AI connection identifier, or <c>null</c> to clear it.</param>
    /// <param name="model">The AI model identifier, or <c>null</c> to clear it.</param>
    /// <param name="reviewTemperature">Optional review temperature override for the job.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task UpdateAiConfigAsync(Guid id, Guid? connectionId, string? model, CancellationToken ct = default, float? reviewTemperature = null);

    /// <summary>
    ///     Records the author the provider reported for the reviewed pull request, overwriting whatever an
    ///     earlier fetch of the same job recorded. No-op when the job no longer exists.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="author">The author the fetch reported.</param>
    /// <param name="ct">The cancellation token.</param>
    Task UpdatePullRequestAuthorAsync(Guid id, PullRequestAuthor author, CancellationToken ct = default);
}
