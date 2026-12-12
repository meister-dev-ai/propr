// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Interface for managing review jobs in the repository.</summary>
public interface IJobRepository : IReviewFileResultStore
{
    /// <summary>Finds active jobs by provider-equivalent coordinates before a first scan exists.</summary>
    Task<IReadOnlyList<ReviewJob>> FindActiveByProviderCoordinatesAsync(
        Guid clientId, ScmProvider provider, string scope,
        string project, string repository, int pullRequestId, CancellationToken ct = default);

    /// <summary>Persists a new review job.</summary>
    Task AddAsync(ReviewJob job, CancellationToken ct = default);

    /// <summary>
    ///     Atomically adds a review job when no matching active duplicate exists for the same PR identity.
    ///     For provider-neutral revisions, active jobs for the same PR but older revisions are cancelled before insert.
    /// </summary>
    Task<TryAddReviewJobResult> TryAddIfNoActiveDuplicateAsync(ReviewJob job, CancellationToken ct = default);

    /// <summary>Returns the first Pending or Processing job for the given PR iteration, or null.</summary>
    /// <param name="organizationUrl">Provider scope URL.</param>
    /// <param name="projectId">Provider project key.</param>
    /// <param name="repositoryId">ID of the repository containing the pull request.</param>
    /// <param name="pullRequestId">Numeric ID of the pull request.</param>
    /// <param name="iterationId">ID of the pull request iteration.</param>
    ReviewJob? FindActiveJob(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId);

    /// <summary>Returns the most-recent Completed job for the given PR iteration, or null.</summary>
    ReviewJob? FindCompletedJob(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId);

    /// <summary>
    ///     Returns the most-recent Failed job for the given PR iteration, or null.
    ///     Used to suppress automatic re-enqueue of a review that already failed at the same revision,
    ///     so that deterministic failures do not loop and require a manual restart instead.
    /// </summary>
    ReviewJob? FindFailedJob(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId);

    /// <summary>All jobs for a client, newest first.</summary>
    /// <param name="clientId">The client identifier to filter jobs by.</param>
    IReadOnlyList<ReviewJob> GetAllForClient(Guid clientId);

    /// <summary>Returns all jobs across all clients, newest first, with optional status filter and pagination.</summary>
    Task<(int total, IReadOnlyList<ReviewJob> items)> GetAllJobsAsync(
        int limit,
        int offset,
        JobStatus? status,
        Guid? clientId = null,
        int? pullRequestId = null,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns a projected page of the review overview list, newest first. Reads only the scalar fields the
    ///     overview renders: the summary comes from the denormalized column and token totals are summed in the
    ///     database, so the result blob and protocol rows are never materialized and the query runs untracked.
    /// </summary>
    Task<(int total, IReadOnlyList<JobListPageItemDto> items)> GetJobListPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        Guid? clientId = null,
        int? pullRequestId = null,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns a projected page of the review overview list, newest first, restricted to the given client
    ///     identifiers. Pass <see langword="null" /> for <paramref name="clientIds" /> to skip the client filter
    ///     entirely, an empty collection to force an empty result, and a populated collection to read across
    ///     several clients in one query.
    /// </summary>
    Task<(int total, IReadOnlyList<JobListPageItemDto> items)> GetJobListPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        IEnumerable<Guid>? clientIds,
        int? pullRequestId = null,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns a page of the review history grouped by pull request, most recently active first, together
    ///     with the total number of pull requests that match. Each group carries every run against that pull
    ///     request and the rollups shown beside it.
    /// </summary>
    /// <remarks>
    ///     <paramref name="limit" /> and <paramref name="offset" /> page over pull requests, not runs, which is
    ///     the grain the history is read at. A caller that pages over runs instead has to hold the whole history
    ///     to group it, and so can never show a complete history without fetching one.
    /// </remarks>
    Task<(int total, IReadOnlyList<PullRequestHistoryGroupDto> items)> GetPullRequestHistoryPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        Guid? clientId = null,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns a page of the review history grouped by pull request, restricted to the given client
    ///     identifiers. Pass <see langword="null" /> for <paramref name="clientIds" /> to skip the client filter,
    ///     an empty collection to force an empty result, and a populated collection to read across several
    ///     clients in one query.
    /// </summary>
    Task<(int total, IReadOnlyList<PullRequestHistoryGroupDto> items)> GetPullRequestHistoryPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        IEnumerable<Guid>? clientIds,
        CancellationToken ct = default);

    /// <summary>Gets a job by id, or null if not found.</summary>
    ReviewJob? GetById(Guid id);

    /// <summary>
    ///     Reads the stored status of a job past the change tracker, or null when the job does not exist.
    /// </summary>
    /// <remarks>
    ///     <see cref="GetById" /> returns the tracked instance once the scope has loaded the job, so it keeps showing the
    ///     status of that load when another scope stops, completes or fails the job later.
    /// </remarks>
    Task<JobStatus?> GetStatusAsync(Guid id, CancellationToken ct = default);

    /// <summary>Returns all jobs with Status == Pending, oldest first.</summary>
    IReadOnlyList<ReviewJob> GetPendingJobs();

    /// <summary>
    ///     Returns at most <paramref name="limit" /> jobs eligible to be claimed, oldest first. Bounded on
    ///     purpose: every host polls this, and a deep queue must not turn each poll cycle into a full scan of
    ///     everything pending. They are candidates only, since the claim decides who actually gets one.
    ///     <para>
    ///         <paramref name="submittedAfter" /> continues from an earlier window's last candidate, so a
    ///         caller whose whole window was ineligible can page deeper instead of starving whatever sits
    ///         behind it. Submission times are effectively unique; a tie missed by the cursor is picked up
    ///         on the next cycle.
    ///     </para>
    /// </summary>
    Task<IReadOnlyList<ReviewJob>> GetClaimCandidatesAsync(
        int limit,
        DateTimeOffset? submittedAfter = null,
        CancellationToken ct = default);

    /// <summary>Returns all jobs currently in the Processing state.</summary>
    Task<IReadOnlyList<ReviewJob>> GetProcessingJobsAsync(CancellationToken ct = default);

    /// <summary>Returns the number of jobs currently in the Processing state.</summary>
    Task<int> CountProcessingJobsAsync(CancellationToken ct = default);

    /// <summary>Updates the retry count for a review job.</summary>
    Task UpdateRetryCountAsync(Guid id, int retryCount, CancellationToken ct = default);

    /// <summary>
    ///     Persists the in-scope changed-file count (denominator of the "files reviewed" progress metric),
    ///     fixed once at dispatch planning. No-op if the job does not exist.
    /// </summary>
    /// <summary>
    ///     Counts the per-file results for a job that reached a terminal successful state — the live numerator
    ///     of the "files reviewed" progress metric. Excludes excluded, failed, and carried-forward files, and is a
    ///     projection-only count that never materializes file-result text. Returns 0 when the job has no results.
    /// </summary>
    Task<int> CountReviewedFilesAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>
    ///     Marks the job as failed with an error message, unless its stored status is completed, stopped, cancelled,
    ///     superseded or refused admission.
    /// </summary>
    /// <remarks>
    ///     The stored status decides, not the status of a tracked instance: a user can stop the job in another scope while
    ///     its review ends with an error, and the late failure must not replace the stop. A completed job has its result
    ///     stored and its comments posted, so an error in a step after the completion does not make it a failed job.
    /// </remarks>
    Task SetFailedAsync(Guid id, string errorMessage, CancellationToken ct = default);

    /// <summary>
    ///     Deletes a job that ended without a review, unless its stored status is stopped, cancelled, superseded or
    ///     refused admission. Returns whether the job was deleted.
    /// </summary>
    /// <remarks>
    ///     The repository compares the stored status, not the status of a tracked instance: a user can stop the job in
    ///     another scope while its execution finds that there is nothing to review, and the stopped job must stay in the
    ///     job's history.
    /// </remarks>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Stores the review result and marks the job completed, unless its stored status is stopped, cancelled,
    ///     superseded or refused admission. Returns whether the job was completed.
    /// </summary>
    /// <remarks>
    ///     The repository compares the stored status, not the status of a tracked instance: a user can stop the job in
    ///     another scope while its review is published, and the late completion must not replace the stop. The method
    ///     also returns false when the job does not exist.
    /// </remarks>
    Task<bool> SetResultAsync(Guid id, ReviewResult result, CancellationToken ct = default);

    /// <summary>
    ///     Atomic compare-and-swap on Status.
    ///     Returns <c>false</c> if the current status does not match <paramref name="from" />.
    /// </summary>
    Task<bool> TryTransitionAsync(Guid id, JobStatus from, JobStatus to, CancellationToken ct = default);

    /// <summary>
    ///     Returns the <see cref="ReviewJob" /> with <c>FileReviewResults</c>
    ///     eagerly loaded, or <see langword="null" /> if no job with the given id exists.
    /// </summary>
    /// <summary>Adds a per-file review result for a job.</summary>
    /// <summary>Updates a per-file review result for a job.</summary>
    /// <summary>
    ///     Returns the <see cref="ReviewJob" /> with <c>Protocols</c> and <c>Protocols.Events</c>
    ///     eagerly loaded, or <see langword="null" /> if no job with the given id exists.
    /// </summary>
    Task<ReviewJob?> GetByIdWithProtocolsAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Returns the <see cref="ReviewJob" /> equivalent to <see cref="GetByIdWithProtocolsAsync" /> for the
    ///     read-only protocol overview, except each <see cref="ProtocolEvent" /> is loaded WITHOUT its
    ///     <see cref="ProtocolEvent.PhaseTimings" /> jsonb column. The overview neither serializes nor reads phase
    ///     timings server-side, and on heavy traces that column dominates the load; excluding it keeps the polled
    ///     overview responsive. The text columns (<c>InputTextSample</c>/<c>SystemPrompt</c>/<c>OutputSummary</c>)
    ///     are loaded only for the events whose bodies the reader's pass-badge resolvers parse, and the output of
    ///     a failed event. Every other event carries no input or prompt, and an empty output when it recorded one,
    ///     because the overview replaces those bodies with a placeholder. Returns <see langword="null" /> if no job
    ///     with the given id exists.
    /// </summary>
    Task<ReviewJob?> GetByIdWithProtocolsForOverviewAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Returns the <see cref="ReviewJob" /> with <c>Protocol</c> and <c>Protocol.Events</c>
    ///     eagerly loaded, or <see langword="null" /> if no job with the given id exists.
    ///     This is the only sanctioned path for reading protocol data (ReviewJob is the aggregate root).
    /// </summary>
    [Obsolete("Use GetByIdWithProtocolsAsync instead.")]
    Task<ReviewJob?> GetByIdWithProtocolAsync(Guid id, CancellationToken ct = default);

    /// <summary>Marks the job as cancelled. No-op if the job does not exist or is already in a terminal state.</summary>
    Task SetCancelledAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Marks the job as superseded because a newer push arrived for the same pull request.
    ///     No-op if the job does not exist or is already in a terminal state.
    /// </summary>
    Task SetSupersededAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Marks the job as superseded on the condition that it still holds <paramref name="expectedStatus" />,
    ///     and returns the state it held before, or <see langword="null" /> when it held another status and this
    ///     call changed nothing. Two callers retiring the same job therefore get one answer each about which of
    ///     them retired it, and only that one may put it back.
    /// </summary>
    Task<SupersededReviewJobState?> TrySupersedeAsync(
        Guid id,
        JobStatus expectedStatus,
        CancellationToken ct = default);

    /// <summary>
    ///     Puts a job that is still superseded back into the state <see cref="TrySupersedeAsync" /> reported,
    ///     status and lifecycle fields together, and returns whether it was restored. A job another writer has
    ///     moved on since keeps the status that writer decided.
    /// </summary>
    Task<bool> TryRestoreSupersededAsync(
        Guid id,
        SupersededReviewJobState state,
        CancellationToken ct = default);

    /// <summary>
    ///     Marks the job as stopped because a user stopped it, and reports whether this call stopped it.
    /// </summary>
    /// <remarks>
    ///     Only a job whose stored status is still active moves: queued, processing, held for budget, stopped at a budget
    ///     cap or held for admission. A job that completed, failed or ended otherwise keeps its status, also when the
    ///     caller read it as active before another scope finished it.
    /// </remarks>
    Task<bool> SetStoppedAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    ///     Marks the job as stopped because the registered execution authority stopped it, recording the
    ///     authority's text as the job's error message, and reports whether this call stopped it. Only a job whose
    ///     stored status is still active moves, as for <see cref="SetStoppedAsync(Guid, CancellationToken)" />.
    /// </summary>
    Task<bool> SetStoppedAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>
    ///     Marks the job budget-exceeded because a hard cap was reached mid-review, recording the binding scope,
    ///     cap kind, threshold, and spend as the reason. No-op if the job does not exist or is already in a
    ///     deliberate terminal state (completed, failed, cancelled, superseded, or stopped).
    ///     The scope, threshold and spend are null where the refusal that stopped the review named no cap, and
    ///     the job then records that a budget stopped it without detailing which one. The cap kind carries no
    ///     such null: a refusal naming no cap is recorded as the hard cap.
    /// </summary>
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
    /// <param name="policyFingerprint">
    ///     The client's admission bounds as they stood at the refusal. An automatic trigger compares it with
    ///     the client's current bounds to decide whether to review the same pull request head again.
    /// </param>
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
    ///     Returns the pull request head that review admission last refused for this client, together with the
    ///     bounds it was refused under, or null where admission refused no review of this pull request.
    /// </summary>
    /// <remarks>
    ///     A refused review counts as the review of its head. An automatic trigger reads this so it creates no
    ///     second job for a head that measures the same and would be refused again, and each attempt transfers
    ///     the repository again before it is.
    /// </remarks>
    /// <param name="clientId">The client identifier.</param>
    /// <param name="organizationUrl">The provider scope path of the pull request.</param>
    /// <param name="projectId">The provider project key of the pull request.</param>
    /// <param name="repositoryId">The repository identifier.</param>
    /// <param name="pullRequestId">The pull request number.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<RefusedReviewAdmission?> GetLatestRefusedAdmissionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        CancellationToken ct = default);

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
    ///     Returns the unfinished jobs for the given provider scope/project combination: Pending, Processing,
    ///     BudgetHeld, BudgetExceeded and AdmissionHeld.
    /// </summary>
    Task<IReadOnlyList<ReviewJob>> GetActiveJobsForConfigAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        CancellationToken ct = default);

    /// <summary>
    ///     The repository identity a previous review of this pull request recorded, or
    ///     <see langword="null" /> when none has run or the answer would be ambiguous.
    /// </summary>
    /// <remarks>
    ///     Configuration records a repository by name, so a webhook has no reason to hold the provider's
    ///     identity for it. A review that has already run does hold it, and holds the one the review
    ///     itself used, which makes history a better source than asking the provider again: no
    ///     credential, no network call, and nothing to fail.
    ///     <para>
    ///         A pull request number can be unique only within a repository, so the
    ///         number alone cannot identify one. Jobs carrying the requested repository name are preferred,
    ///         and an answer is given only when the candidates agree on a single identity.
    ///     </para>
    /// </remarks>
    Task<string?> FindRecordedRepositoryIdAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryName,
        int pullRequestId,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns jobs for a specific pull request, newest first, with pagination.
    ///     Includes <c>Protocols</c> and <c>Protocols.Events</c> eagerly loaded.
    /// </summary>
    Task<IReadOnlyList<ReviewJob>> GetByPrAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int page,
        int pageSize,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns the most-recent Completed job for the given PR iteration with
    ///     <see cref="ReviewJob.FileReviewResults" /> eagerly loaded, or <see langword="null" />.
    /// </summary>
    Task<ReviewJob?> GetCompletedJobWithFileResultsAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns the most-recent Completed job for the given pull request whose persisted revision key matches
    ///     the supplied stored revision key, with <see cref="ReviewJob.FileReviewResults" /> eagerly loaded, or
    ///     <see langword="null" />.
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
    ///     Returns the most-recent terminal review job usable as a cross-revision carry-forward baseline for the
    ///     given pull request: any job in a terminal state (<see cref="JobStatus.Completed" />,
    ///     <see cref="JobStatus.Failed" />, <see cref="JobStatus.Cancelled" />, or
    ///     <see cref="JobStatus.Superseded" />) that is not <paramref name="excludeJobId" /> and whose stored
    ///     revision key differs from <paramref name="currentRevisionKey" />. Candidates are ranked by count of
    ///     usable reviewed file results (descending) and then most-recent completion, with plain
    ///     <see cref="JobStatus.Cancelled" /> (abandoned pull request) deprioritized. <see cref="ReviewJob.FileReviewResults" />
    ///     is eagerly loaded. Returns <see langword="null" /> when no such job exists.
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
    ///     Returns the revision the given client last engaged with for the given pull request, or
    ///     <see langword="null" /> when that client has no job on record for it. The result is scoped to
    ///     <paramref name="clientId" />: two clients configured against the same repository engage independently.
    /// </summary>
    /// <remarks>
    ///     A job in any status counts, including a still-running one, because a first review in flight is engagement.
    ///     The exceptions are <see cref="JobStatus.BudgetHeld" />, <see cref="JobStatus.BudgetExceeded" /> and
    ///     <see cref="JobStatus.Stopped" />. A job blocked at a budget cap is resumed by restarting it once budget frees,
    ///     so counting it would leave the pull request permanently at a revision no review was completed for. A stopped
    ///     job reviewed nothing, so counting it would let a stop take the place of the first review, and a client that
    ///     reviews only the first increment would review no later push of the pull request.
    /// </remarks>
    Task<EngagedReviewRevision?> GetLatestEngagedRevisionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns the terminal review job for the given pull request and persisted revision key that has the most
    ///     reusable completed file results, with <see cref="ReviewJob.FileReviewResults" /> eagerly loaded, or
    ///     <see langword="null" />.
    /// </summary>
    Task<ReviewJob?> GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string storedRevisionKey,
        CancellationToken ct = default);

    /// <summary>Persists the AI connection snapshot captured at job-start time.</summary>
    Task UpdateAiConfigAsync(Guid id, Guid? connectionId, string? model, CancellationToken ct = default, float? reviewTemperature = null);

    /// <summary>Persists the PR context snapshot captured after job creation.</summary>
    Task UpdatePrContextAsync(
        Guid id,
        string? prTitle,
        string? prRepositoryName,
        string? prSourceBranch,
        string? prTargetBranch,
        CancellationToken ct = default);

    /// <summary>
    ///     Persists the author the provider reported for the reviewed pull request, overwriting whatever an
    ///     earlier fetch of the same job recorded. No-op when the job no longer exists.
    /// </summary>
    Task UpdatePullRequestAuthorAsync(Guid id, PullRequestAuthor author, CancellationToken ct = default);
}
