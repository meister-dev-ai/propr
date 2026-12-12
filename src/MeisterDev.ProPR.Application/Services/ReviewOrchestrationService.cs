// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Extensibility.Execution;
using MeisterDev.ProPR.Application.Features.Providers.Identity;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Orchestrates the end-to-end process of handling a review job.
/// </summary>
public sealed partial class ReviewOrchestrationService(
    IReviewJobExecutionStore jobs,
    IPullRequestFetcher prFetcher,
    IScmProviderRegistry providerRegistry,
    IClientRegistry clientRegistry,
    IReviewPrScanWatermarkStore prScanRepository,
    IProtocolRecorder protocolRecorder,
    IReviewContextToolsFactory reviewContextToolsFactory,
    IRepositoryInstructionFetcher instructionFetcher,
    IRepositoryExclusionFetcher exclusionFetcher,
    IRepositoryInstructionEvaluator instructionEvaluator,
    IOptions<AiReviewOptions> options,
    ILogger<ReviewOrchestrationService> logger,
    IAiRuntimeResolver aiRuntimeResolver,
    IFileByFileReviewOrchestrator fileByFileReviewOrchestrator,
    IPromptOverrideService? promptOverrideService = null,
    IProviderActivationService? providerActivationService = null,
    IReviewRepositoryWorkspaceManager? workspaceManager = null,
    IClientScmConnectionRepository? scmConnectionRepository = null,
    IReviewArchiveIngestionService? reviewArchiveIngestionService = null,
    IPostedCommentOriginStore? postedCommentOriginStore = null,
    ICodeInsightFindingIngestionService? codeInsightFindingIngestionService = null,
    IBudgetCapsProvider? budgetCapsProvider = null,
    IReviewSpendAccumulator? spendAccumulator = null,
    IBudgetScopeAccessor? budgetScopeAccessor = null,
    IBudgetEventPublisher? budgetEventPublisher = null,
    IPostedFindingIndex? postedFindingIndex = null,
    IReviewJobLeaseStore? leaseStore = null,
    IOptions<PublicApplicationOptions>? publicApplicationOptions = null,
    ITenantReasoningCapturePolicyProvider? reasoningCapturePolicies = null,
    IReviewAdmissionNotice? admissionNotice = null,
    IExecutionScopeAccessor? executionScopeAccessor = null,
    IExecutionAdmission? executionAdmission = null,
    IFindingTypeVocabularyProvider? findingTypeVocabularyProvider = null,
    IReviewTimeLimitReader? timeLimits = null,
    ISkippedReviewJobStore? skippedJobs = null) : IReviewJobProcessor, IReviewResultPublisher
{
    private const string LocalWorkspacePreparedEventName = "local_workspace_prepared";
    private const string LocalWorkspaceFailedEventName = "local_workspace_failed";
    private const string LocalWorkspaceFallbackAppliedEventName = "local_workspace_fallback_applied";

    // Reply left on a freshly posted thread that the client's post configuration marks for auto-resolution.
    private const string AutoResolvedNote = "Auto-resolved by ProPR post configuration.";

    private readonly AiReviewOptions _opts = options.Value;

    private ReviewJobReuse? _reuse;

    /// <summary>
    ///     The shared adopt-prior-work rules, self-built from this service's own dependencies so nothing
    ///     changes for callers that construct this service directly. The dispatch preparer resolves the
    ///     same type from the container, and that keeps a remote review adopting exactly what a
    ///     local one would.
    /// </summary>
    private ReviewJobReuse Reuse => this._reuse ??= new ReviewJobReuse(jobs, prScanRepository, logger, providerRegistry);

    /// <summary>Processes the given review job end-to-end.</summary>
    public async Task ProcessAsync(ReviewJob job, CancellationToken ct)
    {
        if (providerActivationService is not null && !await providerActivationService.IsEnabledAsync(job.Provider, ct))
        {
            await jobs.SetFailedAsync(
                job.Id,
                "The provider family is currently disabled by system administration.",
                ct);
            return;
        }

        var reviewerContext = await this.ResolveReviewerAsync(job, ct);

        var resolvedReviewRuntime = await this.ResolveAiConnectionAsync(job, ct);
        if (resolvedReviewRuntime is null)
        {
            return;
        }

        var budgetScope = await this.TryCreateBudgetScopeAsync(job, ct);
        using var budgetScopeHandle = budgetScope is null ? null : budgetScopeAccessor!.BeginScope(budgetScope);

        var executionScope = await this.TryCreateExecutionScopeAsync(job, ct);
        using var executionScopeHandle = executionScope is null ? null : executionScopeAccessor!.BeginScope(executionScope);

        ReviewPipelineResult? pipelineResult = null;

        // A failure of the file reviews ends the pipeline with an exception, which carries the partial result but not
        // the pull request. The pipeline records the pull request it reviews here, and the failure handler publishes
        // the partial result against it.
        var reviewedPullRequest = new ReviewedPullRequest();

        try
        {
            pipelineResult = await this.RunReviewPipelineAsync(
                job,
                reviewedPullRequest,
                reviewerContext.ConfiguredTriggerReviewer,
                resolvedReviewRuntime.Value.ChatClient,
                resolvedReviewRuntime.Value.Capabilities,
                resolvedReviewRuntime.Value.LogicalModelName,
                resolvedReviewRuntime.Value.ConfiguredModelId,
                ct);
        }
        catch (BudgetHardCapReachedException ex)
        {
            // A refusal relayed from the control plane names the cap condition without carrying the cap, and
            // the scope this replica holds then names it. The job is finalised as budget-exceeded either way,
            // because a retry of it meets the same cap.
            await this.HandleBudgetCutAsync(job, ex.ResolveBreach(budgetScope?.TrippedBreach), ct);
            return;
        }
        catch (ExecutionStoppedException ex)
        {
            // The stop is already recorded on the job, the way an administrator's stop is, so nothing is written.
            LogExecutionStopped(logger, job.Id, ex.StopMessage);
            return;
        }
        catch (PartialReviewFailureException ex)
        {
            // A hard-cap trip can surface wrapped as a partial failure; treat it as budget-exceeded if the scope
            // tripped, otherwise fall back to the normal partial-failure handling.
            if (await this.TryHandleBudgetCutAsync(job, budgetScope, ct))
            {
                return;
            }

            if (executionScope?.StopRequested == true)
            {
                LogExecutionStopped(logger, job.Id, executionScope.StopMessage ?? string.Empty);
                return;
            }

            await this.HandlePartialReviewFailureAsync(job, reviewedPullRequest.PullRequest, ex, ct);
            return;
        }
        catch (Exception ex)
        {
            if (await this.TryHandleBudgetCutAsync(job, budgetScope, ct))
            {
                return;
            }

            // A stop surfaces here wrapped, or as the cancellation the lease heartbeat raises once it reads the
            // stopped status. Either way the job is stopped, not failed.
            if (executionScope?.StopRequested == true)
            {
                LogExecutionStopped(logger, job.Id, executionScope.StopMessage ?? string.Empty);
                return;
            }

            // A user stop persists Stopped and then cancels the token of the review; a host shutdown and the loss of
            // the lease cancel the same token. None of them is a failure of the review. The worker tells them apart
            // and finalizes the job, so the cancellation goes on to it.
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                LogReviewCancelled(logger, job.Id);
                throw;
            }

            // A stopped job whose review ended with a cancellation before its token fired keeps its status. The stored
            // status decides: the tracked job of this scope shows the status of its last load, and another scope stores
            // the stop.
            if (ex is OperationCanceledException && await jobs.GetStatusAsync(job.Id, CancellationToken.None) == JobStatus.Stopped)
            {
                LogReviewCancelled(logger, job.Id);
                return;
            }

            LogReviewFailed(logger, job.Id, ex);
            await jobs.SetFailedAsync(job.Id, ex.Message, ct);
            return;
        }

        // A completed run that stopped scanning at the per-increment soft cap emits a soft-cap event (the hard-cut
        // path returns above, so at most one event fires per job).
        if (budgetScope?.IncrementSoftCapBreach is { } incrementSoftCapBreach)
        {
            await this.EmitBudgetEventAsync(job, incrementSoftCapBreach, ct);
        }

        // The watermark moves only for a job that the store completed. A stop stored before the publication mark, a stop
        // that ended the publication and a stop that made the store refuse the completion keep the job from completing,
        // and the watermark then stays where it was, as for a stop that the lease heartbeat reports. The publication
        // returns the answer of the store, so no status read is needed here, and a failed read cannot move the watermark
        // of a job that did not complete.
        if (pipelineResult is { Completed: true })
        {
            await this.SaveScanAsync(job, ct);
        }
        else if (pipelineResult is not null)
        {
            LogWatermarkKeptForUncompletedJob(logger, job.Id);
        }
    }

    private async Task<BudgetScope?> TryCreateBudgetScopeAsync(ReviewJob job, CancellationToken ct)
    {
        if (budgetScopeAccessor is null || budgetCapsProvider is null || spendAccumulator is null)
        {
            return null;
        }

        var caps = await budgetCapsProvider.GetCapsAsync(job.ClientId, ct);
        if (!caps.AnyConfigured)
        {
            return null;
        }

        var baseline = await spendAccumulator.GetBaselineAsync(
            ReviewSpendSubject.For(job),
            DateOnly.FromDateTime(DateTime.UtcNow),
            ct);
        return new BudgetScope(caps, baseline);
    }

    /// <summary>
    ///     Opens the scope the AI calls of this review report their usage under. Only an installation with a
    ///     registered execution authority has one.
    /// </summary>
    private async Task<ExecutionScope?> TryCreateExecutionScopeAsync(ReviewJob job, CancellationToken ct)
    {
        if (executionScopeAccessor is null || executionAdmission is not { IsActive: true })
        {
            return null;
        }

        var tenantId = await clientRegistry.GetTenantIdAsync(job.ClientId, ct);
        return tenantId is { } tenant
            ? new ExecutionScope(new ExecutionIdentity(ExecutionKind.Review, job.Id, job.RetryCount + 1), tenant, job.ClientId)
            : null;
    }

    private async Task<bool> TryHandleBudgetCutAsync(ReviewJob job, BudgetScope? budgetScope, CancellationToken ct)
    {
        if (budgetScope?.TrippedBreach is not { } breach)
        {
            return false;
        }

        await this.HandleBudgetCutAsync(job, breach, ct);
        return true;
    }

    /// <summary>
    ///     Finalises the job as budget-exceeded. A null <paramref name="breach" /> means the refusal reached
    ///     this replica without naming a cap, and the job then records that a budget stopped it with no scope,
    ///     threshold or spend beside it.
    /// </summary>
    private async Task HandleBudgetCutAsync(ReviewJob job, BudgetBreach? breach, CancellationToken ct)
    {
        LogBudgetHardCapReached(logger, job.Id, breach?.Scope, breach?.ThresholdUsd, breach?.SpentUsd);
        await jobs.SetBudgetExceededAsync(
            job.Id,
            breach?.Scope,
            breach?.CapKind ?? BudgetCapKind.Hard,
            breach?.ThresholdUsd,
            breach?.SpentUsd,
            ct);

        if (breach is null)
        {
            // No event for a cap nothing here read. An event row names a scope, a threshold and a spend, and
            // inventing the three would report a cap the client never configured. The replica that refused
            // enforces the cap it holds and records the event for it.
            return;
        }

        await this.EmitBudgetEventAsync(job, breach, ct);
    }

    /// <summary>Publishes a budget event for a reached cap, for a downstream alerting capability. Never throws.</summary>
    private async Task EmitBudgetEventAsync(ReviewJob job, BudgetBreach breach, CancellationToken ct)
    {
        if (budgetEventPublisher is null)
        {
            return;
        }

        await budgetEventPublisher.PublishAsync(
            BudgetEventNotification.FromBreach(breach, job.ClientId, job.Id, job.PullRequestId, job.IterationId),
            ct);
    }

    private async Task<ReviewPipelineResult?> RunReviewPipelineAsync(
        ReviewJob job,
        ReviewedPullRequest reviewedPullRequest,
        ReviewerIdentity? reviewer,
        IChatClient overrideChatClient,
        AgentReviewRuntimeCapabilities runtimeCapabilities,
        string? defaultReviewLogicalModelName,
        Guid? defaultReviewConfiguredModelId,
        CancellationToken ct)
    {
        LogReviewStarted(logger, job.Id, job.PullRequestId);

        var (isNewIteration, baselineJob, baselineIsFullCoverage, resumeJob, compareToIterationId, compareToReviewRevision,
                failedBaselineFilePaths) =
            await this.LoadScanStateAsync(job, ct);

        // Lightweight fetch: get branch names so the workspace can be prepared before the
        // full content fetch, which avoids per-file provider requests.
        var prRef = await this.FetchPullRequestRefAsync(job, ct);

        // Prepare workspace early using branch names; full content fetch uses it below. Preparation carries
        // the client's repository-size bound and stops the transfer that passes it, which is reported here as
        // the refusal that bound stands for.
        var workspacePreparation = await this.PrepareWorkspaceForFetchAsync(job, prRef, ct);
        if (workspacePreparation.Failure?.RepositorySizeBreach is { } sizeBreach)
        {
            await this.RefuseOversizedRepositoryAsync(job, sizeBreach, ct);
            return null;
        }

        var earlyWorkspace = workspacePreparation.Workspace;

        // The workspace is released in one place, covering every exit from the pipeline below: a skip, a
        // stop, a throw, and a published review. When disposal was spread across the exit paths, the
        // cancelled-before-file-review path omitted it and leaked its lease, which held a mirror and a
        // checkout as referenced for the remaining process lifetime. Disposal is idempotent, so the dispatch
        // path releasing the workspace when file review ends needs no exception here.
        try
        {
            var pr = await this.FetchPullRequestAsync(
                job,
                compareToIterationId,
                compareToReviewRevision,
                earlyWorkspace,
                failedBaselineFilePaths,
                ct);
            if (pr is null)
            {
                return null;
            }

            // Azure DevOps anchors an inline comment through the iteration comparison the review was fetched with.
            // A file whose review failed in the baseline joins the review also when it did not change since the
            // compared iteration, and that comparison then does not contain the file. When such a file is part of
            // the review, ProPR anchors the comments to the full diff of the pull request, as for a review without a
            // baseline. The full diff contains every reviewed file, and the line numbers of a comment refer to the
            // reviewed iteration in both views.
            var publicationCompareToIterationId = ReviewsFilesOutsideTheComparison(pr, failedBaselineFilePaths)
                ? null
                : compareToIterationId;

            var providerCapabilities = providerRegistry.GetRegisteredCapabilities(job.Provider) ?? [];

            // This is the execution-side copy of the rule intake also applies before queueing anything, and the
            // two have to agree: this one deletes the job rather than recording a skip, so a review intake let
            // through would otherwise vanish here with nothing said. A job that carries an explicit request
            // passes both. Without new commits there is nothing to review; a reply is the thread pass's business.
            if (!isNewIteration && !job.AllowUnchangedResubmission)
            {
                return await this.SkipAndFinalizeAsync(
                    job,
                    () => LogSkippedNoChange(logger, job.Id, job.PullRequestId),
                    ct);
            }

            await this.AddOptionalReviewerIfSupportedAsync(job, reviewer, providerCapabilities, ct);

            var (systemContext, carriedForwardPaths) = await this.BuildReviewContextAsync(
                job,
                pr,
                baselineJob,
                baselineIsFullCoverage,
                resumeJob,
                overrideChatClient,
                runtimeCapabilities,
                defaultReviewLogicalModelName,
                defaultReviewConfiguredModelId,
                workspacePreparation,
                ct);

            if (systemContext is null)
            {
                return await this.SkipAndFinalizeAsync(
                    job,
                    () => LogSkippedNoChange(logger, job.Id, job.PullRequestId),
                    ct);
            }

            // The last point on this path at which nothing has been spent: the workspace is prepared, prior work
            // is adopted, and the next step reads files for the model. What the review would take on is measured
            // here and weighed against the bounds the client set.
            if (await this.RefuseOversizedReviewAsync(job, pr, systemContext, carriedForwardPaths, ct))
            {
                return null;
            }

            pr = await this.AttachLinkedItemsAsync(job, pr, systemContext, ct);

            if (await this.IsJobStoppedAsync(job))
            {
                LogJobCancelledBeforeFileReview(logger, job.Id);
                return null;
            }

            // The partial result of failed file reviews is published against this pull request. Its authorized identity
            // is the account the summary is published under, and its threads are the threads a provider checks for the
            // comments ProPR already posted.
            reviewedPullRequest.PullRequest = pr;
            var result = await this.DispatchFileReviewAsync(job, pr, systemContext, overrideChatClient, ct);
            result = ReviewSuggestedFixValidator.Bind(result, pr, job.ReviewRevisionReference?.HeadSha);

            if (await this.IsJobStoppedAsync(job))
            {
                LogJobCancelledAfterFileReview(logger, job.Id);
                return null;
            }

            if (carriedForwardPaths.Count > 0)
            {
                result = result with { CarriedForwardFilePaths = carriedForwardPaths };
            }

            if (string.IsNullOrWhiteSpace(result.Summary) && result.Comments.Count == 0)
            {
                return await this.SkipAndFinalizeAsync(
                    job,
                    () => LogSkippedEmptyReview(logger, job.Id, job.PullRequestId),
                    ct);
            }

            // Final status re-check immediately before the only step that posts to the provider. In a
            // multi-instance deployment a manual stop may land on another instance and never reach this
            // instance's cancellation token, so the persisted status is the last line of defence against
            // publishing the review of a job a user has stopped (or that was cancelled/superseded).
            if (await this.IsJobStoppedAsync(job))
            {
                LogJobCancelledAfterFileReview(logger, job.Id);
                return null;
            }

            var completed = await this.PublishReviewResultAsync(job, pr, result, publicationCompareToIterationId, ct);

            // The review archive and the activity of the pull request record completed reviews only, so a publication
            // that a stop ended or whose completion the store refused retains no increment.
            if (completed)
            {
                await this.RetainIncrementDiffsAsync(job, pr, ct);
            }

            return new ReviewPipelineResult(pr, completed);
        }
        finally
        {
            await DisposeEarlyWorkspaceAsync(earlyWorkspace, workspacePreparation);
        }
    }

    private async Task AddOptionalReviewerIfSupportedAsync(
        ReviewJob job,
        ReviewerIdentity? reviewer,
        IReadOnlyCollection<string> providerCapabilities,
        CancellationToken ct)
    {
        if (reviewer is null)
        {
            return;
        }

        if (!providerCapabilities.Any(capability => string.Equals(
                capability,
                "reviewAssignment",
                StringComparison.Ordinal)))
        {
            return;
        }

        await providerRegistry.GetReviewAssignmentService(job.Provider)
            .AddOptionalReviewerAsync(job.ClientId, job.CodeReviewReference, reviewer, ct);
    }

    private async Task<ReviewPipelineResult?> SkipAndFinalizeAsync(
        ReviewJob job,
        Action logSkip,
        CancellationToken ct)
    {
        logSkip();
        await this.DeleteSkippedJobAndSaveScanAsync(job, ct);
        return null;
    }

    // The status is read from the store. The tracked job keeps the status that this scope loaded, so it does not show a
    // stop or a cancellation that another request or another instance stored.
    private async Task<bool> IsJobStoppedAsync(ReviewJob job)
    {
        return IsStopStatus(await jobs.GetStatusAsync(job.Id, CancellationToken.None));
    }

    private static bool IsStopStatus(JobStatus? status)
    {
        return status is JobStatus.Cancelled or JobStatus.Superseded or JobStatus.Stopped
            or JobStatus.BudgetExceeded or JobStatus.BudgetHeld or JobStatus.AdmissionRefused or JobStatus.AdmissionHeld;
    }

    // Passive archive observer: when the producing connection opted in to diff retention, persist the
    // increment's per-file canonical unified diffs into the review-archive store. This runs after the
    // review is otherwise complete and decided. It never alters review behavior, deduplication, memory,
    // or the scope snapshot; the changed-file diffs are already in hand on the fetched pull request, so
    // no additional provider call is made. When retention is off it performs no diff-building work, and
    // when the archive consumer is absent it is a no-op.
    private async Task RetainIncrementDiffsAsync(ReviewJob job, PullRequest pr, CancellationToken ct)
    {
        if (reviewArchiveIngestionService is null || scmConnectionRepository is null)
        {
            return;
        }

        try
        {
            var connection = await this.ResolveRetentionConnectionAsync(job, ct);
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

    // Passive provenance observer: persist a mapping from each provider comment this posting pass created back
    // to the originating job. Two readers depend on it. Thread retention stamps the job onto retained comments,
    // and authorship attribution uses it to recognise ProPR's own comments when the crawl sees them again.
    //
    // It records regardless of the thread-retention opt-in, which the second reader needs. A pull-request
    // summary is the only thread ProPR posts that carries no finding, so nothing else identifies it: without
    // provenance it comes back looking like a human thread ProPR failed to raise, and the reviewer's own
    // summary is charged against its recall. What is stored here is ProPR's own record of what it posted (ids
    // and timestamps, no comment content), which is a narrower thing than the retained threads the opt-in
    // governs.
    //
    // Strictly best-effort: wrapped so that nothing it does can disrupt or change publishing. When the store is
    // absent or no provider comment ids were captured, it records nothing.
    private async Task RecordPostedCommentOriginsAsync(
        ReviewJob job,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        CancellationToken ct)
    {
        if (postedCommentOriginStore is null || diagnostics.PostedComments.Count == 0)
        {
            return;
        }

        try
        {
            var postedAt = DateTimeOffset.UtcNow;
            var entries = diagnostics.PostedComments
                .Where(comment => !string.IsNullOrWhiteSpace(comment.ProviderCommentId))
                .Select(comment => new PostedCommentOriginEntry(
                    job.ClientId,
                    job.RepositoryId,
                    job.PullRequestId,
                    comment.ProviderThreadId,
                    comment.ProviderCommentId,
                    job.Id,
                    postedAt))
                .ToList();

            if (entries.Count == 0)
            {
                return;
            }

            await postedCommentOriginStore.RecordAsync(entries, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogPostedCommentOriginRecordingFailed(logger, job.Id, ex);
        }
    }

    // The single-reply counterpart of the findings recording above. A reply ProPR posts into an existing thread
    // is as much its own comment as a finding it raised, and provenance is the only thing that still says so on
    // the crawl path, where no connection and therefore no token identity exists to fall back to.
    //
    // Same best-effort posture, for the same reason: the reply is already on the pull request by the time this
    // runs, and a bookkeeping failure must not undo it or fail the job. An adapter that reported no comment id
    // leaves the reply posted and unrecorded rather than blocking it.
    private async Task RecordPostedReplyOriginAsync(
        ReviewJob job,
        string providerThreadId,
        string? providerCommentId,
        CancellationToken ct)
    {
        if (postedCommentOriginStore is null || string.IsNullOrWhiteSpace(providerCommentId))
        {
            return;
        }

        try
        {
            await postedCommentOriginStore.RecordAsync(
                [
                    new PostedCommentOriginEntry(
                        job.ClientId,
                        job.RepositoryId,
                        job.PullRequestId,
                        providerThreadId,
                        providerCommentId,
                        job.Id,
                        DateTimeOffset.UtcNow),
                ],
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogPostedCommentOriginRecordingFailed(logger, job.Id, ex);
        }
    }

    /// <summary>
    ///     Indexes the findings this job actually posted, so a later increment can recognise the same concern
    ///     coming back and keep it off the pull request.
    /// </summary>
    /// <remarks>
    ///     Written here rather than inside a provider adapter for three reasons: the client, repository, pull
    ///     request and job identifiers are all in scope; it is already outside the per-thread posting failure
    ///     isolation, so an index problem cannot be mistaken for a posting problem; and it is provider-neutral.
    ///     <para>
    ///         It runs once, after publishing has finished. That ordering is load-bearing: a lookup during the
    ///         next job can only ever see earlier jobs' rows, so this index is strictly cross-increment and
    ///         never second-guesses the per-job deduplication that governs one review's own output.
    ///     </para>
    ///     <para>
    ///         The summary thread is excluded. It is not a finding, and pairing it as one would index review
    ///         prose under a thread that never carried a concern.
    ///     </para>
    /// </remarks>
    private async Task IndexPostedFindingsAsync(
        ReviewJob job,
        ReviewResult result,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        IReadOnlySet<string> autoResolvedThreadIds,
        CancellationToken ct)
    {
        if (postedFindingIndex is null || diagnostics.PostedComments.Count == 0)
        {
            return;
        }

        try
        {
            var unclaimed = diagnostics.PostedComments
                .Where(posted => posted.ThreadKind == PostedReviewCommentKind.Inline)
                .ToList();
            var entries = new List<PostedFindingEntry>(result.Comments.Count);

            foreach (var comment in result.Comments)
            {
                var matchIndex = unclaimed.FindIndex(posted =>
                    string.Equals(posted.FilePath, comment.FilePath, StringComparison.Ordinal)
                    && posted.Line == comment.LineNumber);
                if (matchIndex < 0)
                {
                    continue;
                }

                var posted = unclaimed[matchIndex];
                unclaimed.RemoveAt(matchIndex);

                // Only a thread the provider named can be reported back as the duplicated one. Every provider
                // that creates a thread supplies its own identifier, so this excludes nothing but the case
                // where none was created at all.
                if (string.IsNullOrWhiteSpace(posted.ProviderThreadId))
                {
                    continue;
                }

                entries.Add(
                    new PostedFindingEntry(
                        job.ClientId,
                        job.RepositoryId,
                        job.PullRequestId,
                        posted.ProviderThreadId,
                        job.Id,
                        job.IterationId,
                        comment.FilePath,
                        comment.Severity,
                        comment.Message,
                        autoResolvedThreadIds.Contains(posted.ProviderThreadId ?? string.Empty)));
            }

            if (entries.Count == 0)
            {
                return;
            }

            await postedFindingIndex.RecordPostedFindingsAsync(entries, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogPostedFindingIndexingFailed(logger, job.Id, ex);
        }
    }

    // Passive code-insight observer: materialise the increment's findings as durable records with stable
    // identifiers, so quality analytics have something to attach tags, dispositions, and roll-ups to. This
    // runs after the review result is persisted and decided, over the UNFILTERED finding set: the
    // minimum-severity filter governs provider publication only, and a suppressed finding is still a
    // finding that was produced. It never alters review behaviour, deduplication, memory, or the scope
    // snapshot, and when the consumer is absent it is a no-op.
    private async Task CollectCodeInsightFindingsAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewResult result,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        ReviewResult publishedResult,
        bool postingEnabled,
        CancellationToken ct)
    {
        if (codeInsightFindingIngestionService is null)
        {
            return;
        }

        try
        {
            var observedAt = DateTimeOffset.UtcNow;
            var revisionKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);

            var evt = new ReviewFindingsProducedEvent(
                job.ClientId,
                job.RepositoryId,
                job.PullRequestId,
                job.Id,
                revisionKey,
                pr.Status.ToString(),
                observedAt,
                ReviewFindingPublicationMapper.BuildProducedFindings(
                    result.Comments, publishedResult.Comments, diagnostics, postingEnabled,
                    ProviderSourceIdentity.FromReviewJob(job, providerRegistry.GetSourceIdentityPolicy(job.Provider)).Value,
                    result.WithheldFindings),
                pr.RepositoryName);

            await codeInsightFindingIngestionService.HandleReviewFindingsProducedAsync(evt, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Code-insight collection failed for PR {PullRequestId}; continuing without collecting.",
                job.PullRequestId);
        }
    }

    private async Task<ClientScmConnectionDto?> ResolveRetentionConnectionAsync(ReviewJob job, CancellationToken ct)
    {
        if (scmConnectionRepository is null)
        {
            return null;
        }

        var host = job.ProviderHost;
        var connections = await scmConnectionRepository.GetByClientIdAsync(job.ClientId, ct);

        return RetentionConnectionResolver.Resolve(connections, host.Provider, host.HostBaseUrl);
    }

    private async Task<Guid?> ResolveModelEvidenceSourceConnectionAsync(ReviewJob job, CancellationToken ct)
    {
        try
        {
            return (await this.ResolveRetentionConnectionAsync(job, ct))?.Id;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Model evidence source connection unavailable for job {JobId}: {FailureType}", job.Id, exception.GetType().Name);
            return null;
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

    // The delete compares the stored status, and the watermark moves only when the delete took place. A job that a user
    // stopped on another instance before this one saw the stop keeps its row and leaves the watermark where it was, as a
    // stop that the lease heartbeat reports does. With a database, the store deletes the job and saves the watermark in
    // one transaction, so a crawl never finds the job gone and the watermark not yet moved. Without one, the delete runs
    // first and the save logs its own failure.
    private async Task DeleteSkippedJobAndSaveScanAsync(ReviewJob job, CancellationToken ct)
    {
        if (skippedJobs is not null)
        {
            var revisionKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);
            if (!await skippedJobs.DeleteAndSaveReviewWatermarkAsync(job, revisionKey, ct))
            {
                LogSkippedJobKept(logger, job.Id);
            }

            return;
        }

        if (!await jobs.DeleteAsync(job.Id, ct))
        {
            LogSkippedJobKept(logger, job.Id);
            return;
        }

        await this.SaveScanAsync(job, ct);
    }

    /// <summary>
    ///     Publishes a result produced elsewhere, through the same publication an in-process review uses.
    ///     <para>
    ///         This exists so a runner's findings and an in-process review end on one publication rather
    ///         than two. Everything publication carries, deduplication at both layers, thread memory,
    ///         posted-comment origins, and per-thread failure isolation, would otherwise have to be
    ///         reimplemented for a remote executor, and a second entry point is how the two would drift.
    ///     </para>
    /// </summary>
    /// <param name="jobId">The job whose findings to publish.</param>
    /// <param name="result">The findings the executor produced.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task PublishAsync(Guid jobId, ReviewResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        var job = jobs.GetById(jobId)
                  ?? throw new InvalidOperationException($"Review job {jobId} cannot be published because it no longer exists.");

        // The pull request is fetched here rather than sent by the executor. Publication needs the live
        // thread state to deduplicate against, and an executor's view of it is both stale and unverifiable.
        var pr = await this.FetchPullRequestAsync(job, null, null, null, [], ct)
                 ?? throw new InvalidOperationException($"Review job {jobId} cannot be published because its pull request could not be read.");

        result = ReviewSuggestedFixValidator.Bind(result, pr, job.ReviewRevisionReference?.HeadSha);
        await this.PublishReviewResultAsync(job, pr, result, null, ct);
    }

    // Returns whether the store completed the job. A refused publication mark, a publication that a stop ended and a
    // completion that the store refused return false.
    private async Task<bool> PublishReviewResultAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewResult result,
        int? compareToIterationId,
        CancellationToken ct)
    {
        Guid? protocolId = null;
        try
        {
            protocolId = await protocolRecorder.BeginAsync(job.Id, job.RetryCount + 1, "posting", ct: ct);
        }
        catch (Exception ex)
        {
            LogProtocolBeginFailed(logger, job.Id, ex);
        }

        // Publication is the one stretch that must not be interrupted: taking the job back while comments
        // are going out is how the same review gets posted twice. Marking it protects the job from reclaim
        // until publication finishes or its own, longer timeout passes.
        //
        // The mark is refused when the job is no longer Processing, which covers stopped, superseded and
        // already terminal. That refusal answers whether this review should be posted at all. Publishing
        // over it puts a review on the pull request for work that was already decided against. The clearest
        // case is a push that supersedes this job while its comments are going out, after which the stale
        // review is posted anyway. The status guard further down only runs after the comments have been
        // posted, so it cannot be what stops this.
        if (leaseStore is not null && !await leaseStore.TryMarkPublishingAsync(job.Id, ct: ct))
        {
            if (protocolId.HasValue)
            {
                await protocolRecorder.SetCompletedAsync(protocolId.Value, "Excluded", 0, 0, 0, 0, null, ct);
            }

            LogPublicationAbandoned(logger, job.Id);
            return false;
        }

        // A stop stored after the mark reaches this instance through the lease heartbeat only at its next renewal, and
        // the comments would keep going out until then. The provider adapter therefore runs this check before each
        // write: it reads the stored status and ends the publication at the first stop it finds. The check cancels the
        // token the publication runs under before it throws, so an adapter that keeps posting after a failed comment
        // lets the stop through. One status read by primary key per write costs little next to the provider request
        // that follows it. A failed read does not hold back the write, because the lease heartbeat still reports a
        // stop at its next renewal.
        using var publication = CancellationTokenSource.CreateLinkedTokenSource(ct);
        JobStatus? stoppedWith = null;
        Func<CancellationToken, Task> endPublicationIfStopped = async _ =>
        {
            JobStatus? status;
            try
            {
                status = await jobs.GetStatusAsync(job.Id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogPublicationStopCheckFailed(logger, job.Id, ex);
                return;
            }

            if (!IsStopStatus(status))
            {
                return;
            }

            stoppedWith = status;
            await publication.CancelAsync();
            publication.Token.ThrowIfCancellationRequested();
        };

        // These variables are declared outside the try block, so a publication that ends with a stop, a cancellation or
        // an error still records the comments that the provider posted before the end.
        ReviewResult? publishResult = null;
        ReviewCommentPostingDiagnosticsDto? diagnostics = null;
        var autoResolvedThreadIds = new HashSet<string>(StringComparer.Ordinal);
        var postedCommentsRecorded = false;

        try
        {
            var preparedResult = this.PrepareResultForPublication(job, pr, result);

            // The client's post configuration governs SCM PUBLICATION only. The persisted result below keeps
            // every finding, so a withheld one is still visible in the review record ("no comment posted" is
            // not "no review"). The published summary carries the count, so what was held back is legible on
            // the pull request itself rather than only to someone who opens ProPR.
            var publicationSettings = new ReviewPublicationSettings(
                await clientRegistry.GetMinimumSeverityToPostAsync(job.ClientId, ct),
                await clientRegistry.GetWithholdOutOfScopeFindingsAsync(job.ClientId, ct),
                await clientRegistry.GetMinimumRiskSeverityToPostAsync(job.ClientId, ct),
                await clientRegistry.GetFindingTypeDestinationsAsync(job.ClientId, ct) ?? FindingPostDestinationMap.Default,
                await clientRegistry.GetMaximumFindingsToPostAsync(job.ClientId, ct));
            var publicationPolicy = ReviewPublicationPolicy.Apply(
                preparedResult,
                publicationSettings,
                this.TryBuildReviewRecordLink(job.Id));
            publishResult = publicationPolicy.PublishResult;

            // The persisted result differs from the prepared one only in a synthesized concern that the policy left out
            // because it restates posted findings: the record keeps it as a withheld finding with that reason.
            var publicationResult = publicationPolicy.RecordResult;

            var scmCommentPostingEnabled = await clientRegistry.GetScmCommentPostingEnabledAsync(job.ClientId, ct);
            var publicationIdentity = ResolvePublicationIdentity(job, pr);
            diagnostics = ReviewCommentPostingDiagnosticsDto.Empty(
                publicationResult.Comments.Count + publicationResult.CarriedForwardCandidatesSkipped,
                publicationResult.CarriedForwardCandidatesSkipped);

            if (scmCommentPostingEnabled)
            {
                var publicationRevision = await this.ResolvePublicationReviewRevisionAsync(job, ct);
                var publicationContext = BuildPublicationContext(
                        job,
                        pr,
                        publicationRevision,
                        publicationIdentity,
                        compareToIterationId) with
                    {
                        FindingBadgeStyle = await clientRegistry.GetFindingBadgeStyleAsync(job.ClientId, ct).ConfigureAwait(false),
                        BeforeProviderWrite = endPublicationIfStopped,
                    };
                if (publishResult.Comments.Any(comment => comment.SuggestedFix is not null))
                {
                    try
                    {
                        var latest = await providerRegistry.GetCodeReviewQueryService(job.Provider)
                            .GetLatestRevisionAsync(job.ClientId, job.CodeReviewReference, ct);
                        publicationContext = publicationContext with { CurrentHeadSha = latest?.HeadSha };
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            ex, "Could not confirm the current revision for suggested fixes in job {JobId}; replacements will be ordinary code.", job.Id);
                    }
                }

                diagnostics = await providerRegistry.GetCodeReviewPublicationService(job.Provider)
                    .PublishReviewAsync(
                        job.ClientId,
                        job.CodeReviewReference,
                        publicationRevision,
                        publishResult,
                        publicationIdentity,
                        publication.Token,
                        publicationContext);

                await this.AutoResolvePostedThreadsAsync(
                    job,
                    publishResult,
                    diagnostics,
                    autoResolvedThreadIds,
                    endPublicationIfStopped,
                    publication.Token);
            }

            // The store refuses the completion when the job was stopped after the last check of its stored status, for
            // example while the provider posted the last comment. The comments that the publication posted exist on the
            // pull request in both cases, so their origins and the index of posted findings are recorded. The
            // code-insight findings describe a completed review, so the service collects them only for a completed job.
            var completed = await jobs.SetResultAsync(job.Id, publicationResult, ct);

            await this.RecordPostedCommentOriginsAsync(job, diagnostics, ct);

            // Both take the list the poster actually worked from. Pairing findings to the threads they became,
            // and reading back the ordinals the poster stamped, are only correct against that same list: the
            // publication policy above can drop findings, and every one it drops shifts the alignment.
            await this.IndexPostedFindingsAsync(job, publishResult, diagnostics, autoResolvedThreadIds, ct);
            postedCommentsRecorded = true;

            if (completed)
            {
                await this.CollectCodeInsightFindingsAsync(job, pr, publicationResult, diagnostics, publishResult, scmCommentPostingEnabled, ct);
            }

            if (protocolId.HasValue)
            {
                await this.RecordPostingDiagnosticsAsync(protocolId.Value, diagnostics, ct);
                await this.RecordSuppressedFindingsAsync(
                    protocolId.Value,
                    diagnostics,
                    ReviewFindingPublicationMapper.MapPublishedOrdinalsToPersisted(publicationResult.Comments, publishResult.Comments),
                    ct);

                // Only when comments were actually going out. With posting disabled nothing was published, so
                // there is nothing the policy kept off the pull request either.
                if (scmCommentPostingEnabled)
                {
                    await this.RecordWithheldFindingsAsync(protocolId.Value, publicationPolicy, ct);
                }

                // A refused completion closes the posting protocol with the outcome that a stop writes to the open
                // protocols of its job.
                await protocolRecorder.SetCompletedAsync(protocolId.Value, completed ? "Completed" : "Abandoned", 0, 0, 0, 0, null, ct);
            }

            if (completed)
            {
                LogReviewCompleted(logger, job.Id);
            }
            else
            {
                LogStoppedBeforeCompletion(logger, job.Id);
            }

            return completed;
        }
        catch (OperationCanceledException ex) when (stoppedWith is { } status)
        {
            // The job keeps its stored status and is not completed, as for a stop that the lease heartbeat reports while
            // the comments go out. The comments posted before the stop are recorded. The posting protocol is closed with
            // the outcome that a stop writes to the open protocols of its job. A stop has closed it already, and a
            // supersede at intake leaves it open.
            if (!postedCommentsRecorded)
            {
                await this.RecordCommentsOfEndedPublicationAsync(job, protocolId, publishResult, diagnostics, autoResolvedThreadIds, ex);
            }

            if (protocolId.HasValue)
            {
                await protocolRecorder.SetCompletedAsync(protocolId.Value, "Abandoned", 0, 0, 0, 0, null, ct);
            }

            LogPublicationStopped(logger, job.Id, status);
            return false;
        }
        catch (Exception ex)
        {
            // A cancellation from the lease heartbeat or a shutdown, and an error after the provider posted comments, end
            // the publication here. The comments that exist on the pull request are recorded before the failure is.
            if (!postedCommentsRecorded)
            {
                await this.RecordCommentsOfEndedPublicationAsync(job, protocolId, publishResult, diagnostics, autoResolvedThreadIds, ex);
            }

            if (protocolId.HasValue)
            {
                // A total publication failure still carries the per-thread provider errors — record them so the
                // diagnostics are not lost when nothing posted.
                if (ex is ReviewCommentPublicationFailedException publicationFailure)
                {
                    await this.RecordPostingDiagnosticsAsync(protocolId.Value, publicationFailure.Diagnostics, ct);
                }

                await protocolRecorder.RecordMemoryEventAsync(
                    protocolId.Value,
                    "memory_operation_failed",
                    JsonSerializer.Serialize(
                        new
                        {
                            operation = "publish_review_result",
                            jobId = job.Id,
                            pullRequestId = job.PullRequestId,
                            iterationId = job.IterationId,
                            repositoryId = job.RepositoryId,
                            clientId = job.ClientId,
                            errorType = ex.GetType().FullName,
                            errorMessage = ex.Message,
                        }),
                    $"Failed while posting the review result: {ex.Message}",
                    ct);
                await protocolRecorder.SetCompletedAsync(protocolId.Value, "Failed", 0, 0, 0, 0, null, ct);
            }

            throw;
        }
        finally
        {
            if (leaseStore is not null)
            {
                // Publication is over either way, so the job stops being protected from reclaim. Uses a
                // token of its own: a cancelled review still has to give this protection back.
                await leaseStore.ClearPublishingAsync(job.Id, CancellationToken.None);
            }
        }
    }

    // Records the origins and the index of the comments that a publication posted before it ended without reaching its
    // own recording, so a later review of the pull request does not post the same findings again. A provider adapter
    // that a cancellation interrupts carries the comments it posted in its exception, and the posting protocol receives
    // those diagnostics as well. After the adapter returned, the diagnostics it returned hold the posted comments. The
    // writes run without the caller's token, because that token can be the cancelled one. Both index writes catch their
    // own failures and are idempotent, so a write that ran before the end and runs again here adds nothing.
    private async Task RecordCommentsOfEndedPublicationAsync(
        ReviewJob job,
        Guid? protocolId,
        ReviewResult? publishResult,
        ReviewCommentPostingDiagnosticsDto? diagnostics,
        IReadOnlySet<string> autoResolvedThreadIds,
        Exception end)
    {
        var interrupted = end as ReviewPublicationInterruptedException;
        var posted = interrupted?.Diagnostics ?? diagnostics;
        if (publishResult is null || posted is null)
        {
            return;
        }

        await this.RecordPostedCommentOriginsAsync(job, posted, CancellationToken.None);
        await this.IndexPostedFindingsAsync(job, publishResult, posted, autoResolvedThreadIds, CancellationToken.None);
        if (interrupted is not null && protocolId.HasValue)
        {
            await this.RecordPostingDiagnosticsAsync(protocolId.Value, interrupted.Diagnostics, CancellationToken.None);
        }
    }

    // Resolve the optional configured trigger reviewer. It says which pull requests ProPR is asked to
    // review and is offered to the provider as a reviewer on the pull request; it decides nothing about
    // which threads are ProPR's.
    private async Task<ResolvedReviewerContext> ResolveReviewerAsync(
        ReviewJob job,
        CancellationToken ct)
    {
        var configuredTriggerReviewer = await clientRegistry.GetReviewerIdentityAsync(job.ClientId, job.ProviderHost, ct);
        return new ResolvedReviewerContext(configuredTriggerReviewer);
    }

    // Resolves the review's chat runtime through the shared resolver. Returns null when it cannot be resolved,
    // having already failed the job with the reason the resolver gave.
    private async Task<(IChatClient ChatClient, AgentReviewRuntimeCapabilities Capabilities, string? LogicalModelName, Guid ConfiguredModelId)?>
        ResolveAiConnectionAsync(ReviewJob job, CancellationToken ct)
    {
        try
        {
            var runtime = await aiRuntimeResolver.ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, ct);
            job.SetAiConfig(runtime.Connection.Id, runtime.Model.RemoteModelId, job.ReviewTemperature);
            await jobs.UpdateAiConfigAsync(job.Id, runtime.Connection.Id, runtime.Model.RemoteModelId, ct, job.ReviewTemperature);
            return (runtime.ChatClient, runtime.Capabilities, runtime.LogicalModelName, runtime.Model.Id);
        }
        catch (AiPurposeBindingNotConfiguredException ex) when (!ct.IsCancellationRequested)
        {
            LogNoAiConnectionConfigured(logger, job.ClientId, job.Id);
            await jobs.SetFailedAsync(job.Id, ex.Message, ct);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Resolution fails for reasons other than an unconfigured client: a model that cannot chat, a
            // profile this host cannot serve, a provider family the tenant does not permit. Reporting all of
            // them as a missing connection sends an operator to the wrong screen and loses the cause, so only
            // the unconfigured case takes that message and the rest are logged with the failure that produced
            // them.
            //
            // A cancelled token is left to propagate, because the worker that owns the job tells a stop, a
            // shutdown and a lost lease apart and finalizes each one differently; failing the job here would
            // overwrite what it recorded. The condition is the token rather than the exception type, so a
            // provider timeout — which arrives as a cancellation with nothing cancelled — still fails the job.
            LogReviewRuntimeUnresolved(logger, job.ClientId, job.Id, ex);
            await jobs.SetFailedAsync(job.Id, ex.Message, ct);
            return null;
        }
    }

    // Load scan state: whether a new revision exists, the reusable carry-forward baseline
    // (with whether it covered its full revision), any same-revision resume job, the provider-neutral
    // delta-compare handle when the baseline is full-coverage, and the files whose review failed in that
    // baseline, which the delta fetch adds to the files it fetches.
    private async Task<(
        bool isNewIteration,
        ReviewJob? baselineJob,
        bool baselineIsFullCoverage,
        ReviewJob? resumeJob,
        int? compareToIterationId,
        ReviewRevision? compareToReviewRevision,
        IReadOnlyList<string> failedBaselineFilePaths)> LoadScanStateAsync(
        ReviewJob job,
        CancellationToken ct)
    {
        // Delegated to the shared reuse service so the dispatch path adopts exactly what this path adopts.
        // Two implementations of "what may this review inherit" would let a remote review become a
        // different review with nothing to show it.
        var state = await this.Reuse.LoadScanStateAsync(job, ct);
        return (
            state.IsNewIteration,
            state.BaselineJob,
            state.BaselineIsFullCoverage,
            state.ResumeJob,
            state.CompareToIterationId,
            state.CompareToReviewRevision,
            state.FailedBaselineFilePaths);
    }

    // Whether the fetched files contain a file whose review failed in the baseline. The delta fetch adds such a
    // file from the full listing of the pull request, so it may lie outside the iteration comparison.
    private static bool ReviewsFilesOutsideTheComparison(PullRequest pr, IReadOnlyList<string> failedBaselineFilePaths)
    {
        if (failedBaselineFilePaths.Count == 0)
        {
            return false;
        }

        var failed = new HashSet<string>(failedBaselineFilePaths, StringComparer.OrdinalIgnoreCase);
        return pr.ChangedFiles.Any(file => failed.Contains(file.Path));
    }

    // T072: Fetch PR and guard the active status — returns null if PR is no longer active (job already updated).
    private async Task<PullRequestRef> FetchPullRequestRefAsync(ReviewJob job, CancellationToken ct)
    {
        return await prFetcher.FetchRefAsync(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.ClientId,
            ct);
    }

    private static async Task DisposeEarlyWorkspaceAsync(
        IReviewRepositoryWorkspace? workspace,
        ReviewRepositoryWorkspacePreparationResult preparation)
    {
        if (workspace is not null && preparation.Succeeded)
        {
            await workspace.DisposeAsync();
        }
    }

    private async Task<ReviewRepositoryWorkspacePreparationResult> PrepareWorkspaceForFetchAsync(
        ReviewJob job,
        PullRequestRef prRef,
        CancellationToken ct)
    {
        if (workspaceManager is null)
        {
            throw new InvalidOperationException("No workspace manager is registered. Local review workspace support is required.");
        }

        var policy = await clientRegistry.GetReviewAdmissionPolicyAsync(job.ClientId, ct) ?? ReviewAdmissionPolicy.None;

        return await workspaceManager.PrepareAsync(
            new ReviewRepositoryWorkspaceRequest(
                job.Id,
                job.ClientId,
                job.Provider,
                job.OrganizationUrl,
                job.CodeReviewReference.Repository,
                job.PullRequestId,
                job.ReviewRevisionReference ?? throw new InvalidOperationException("A review revision is required for local workspace preparation."),
                prRef.SourceBranch,
                prRef.TargetBranch,
                MaxRepositoryMegabytes: policy.MaxRepositoryMegabytes),
            ct);
    }

    private async Task<PullRequest?> FetchPullRequestAsync(
        ReviewJob job,
        int? compareToIterationId,
        ReviewRevision? compareToReviewRevision,
        IReviewRepositoryWorkspace? workspace,
        IReadOnlyList<string> additionalFilePaths,
        CancellationToken ct)
    {
        var pr = await prFetcher.FetchAsync(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            compareToIterationId,
            job.ClientId,
            ct,
            compareToReviewRevision,
            workspace,
            additionalFilePaths.Count > 0 ? additionalFilePaths : null);

        if (pr.Status == PrStatus.Active)
        {
            await this.RecordPullRequestAuthorAsync(job, pr.Author, ct);
            return pr;
        }

        LogPrNoLongerActive(logger, job.PullRequestId, pr.Status, job.Id);
        if (pr.Status == PrStatus.Abandoned)
        {
            LogPrAbandonedCancellingJob(logger, job.PullRequestId, job.Id);
            await jobs.SetCancelledAsync(job.Id, ct);
        }
        else
        {
            await jobs.SetFailedAsync(job.Id, "PR was closed or abandoned before review could begin", ct);
        }

        return null;
    }

    // Recorded from the fetch rather than from the completion. This is the one point where the adapter's fetch
    // result is in hand: every later projection of the pull request rebuilds the record and drops the author,
    // and a completion can be handled on a replica that never performed the fetch. A review that did not
    // complete is excluded by the reader of these columns, not by withholding this write.
    //
    // A fetch that named no author records nothing, which leaves the columns empty. The authenticated identity
    // that performed the fetch is never substituted: it names the connection ProPR posts as, not the person who
    // opened the pull request.
    //
    // The write is isolated from the review. These columns feed metering and nothing in the review reads them,
    // so a write that fails is logged and the review continues rather than failing the job over it. Cancellation
    // is rethrown, because reporting it as a failed write would hide that the job was cancelled.
    private async Task RecordPullRequestAuthorAsync(ReviewJob job, PullRequestAuthor? author, CancellationToken ct)
    {
        if (author is null)
        {
            return;
        }

        try
        {
            await jobs.UpdatePullRequestAuthorAsync(job.Id, author, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPullRequestAuthorNotRecorded(logger, job.Id, ex);
        }
    }

    // Build review context — reuse prior results, fetch instructions and exclusions.
    // Returns (systemContext, carriedForwardPaths); systemContext is null when all files were carried
    // forward with an empty delta (no AI review needed — caller should save scan and delete job).
    private async Task<(ReviewSystemContext? systemContext, List<string> carriedForwardPaths)> BuildReviewContextAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewJob? baselineJob,
        bool baselineIsFullCoverage,
        ReviewJob? resumeJob,
        IChatClient chatClient,
        AgentReviewRuntimeCapabilities runtimeCapabilities,
        string? defaultReviewLogicalModelName,
        Guid? defaultReviewConfiguredModelId,
        ReviewRepositoryWorkspacePreparationResult preparedWorkspace,
        CancellationToken ct)
    {
        var changedFilePaths = pr.ChangedFiles.Select(f => f.Path).ToList();
        var changedPathsSet = new HashSet<string>(changedFilePaths, StringComparer.OrdinalIgnoreCase);

        // Fetch exclusion rules up front: on the partial-baseline (full-fetch) path a baseline-reviewed
        // file that now matches an exclusion rule must be excluded rather than carried forward stale.
        var exclusionRules = await this.FetchExclusionRulesAsync(job, pr, ct);

        // Same-revision resume (files changed at this revision) and cross-revision carry-forward (unchanged
        // files) must never both write a result row for the same path. Resume runs first so a result computed
        // at the current revision wins over an inherited one from an earlier revision.
        // Case-insensitive to match changedPathsSet so the no-duplicate guarantee holds even when resume and
        // carry-forward emit the same logical path in different casing (e.g. src/File.cs vs src/file.cs).
        var claimedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await this.Reuse.ResumePriorFileResultsAsync(job, resumeJob, changedPathsSet, claimedPaths, ct);

        // Against a partial baseline the fetch holds every file of the pull request, and a file the baseline
        // reviewed carries forward only when it did not change since the baseline. The mirror of the workspace
        // answers that by comparing the head of the baseline with the reviewed head.
        var pathsChangedSinceBaseline = baselineJob is not null && !baselineIsFullCoverage
            ? await LoadPathsChangedSinceAsync(preparedWorkspace.Workspace, baselineJob, ct)
            : null;
        var carriedForwardPaths = await this.Reuse.CarryForwardBaselineResultsAsync(
            job, baselineJob, baselineIsFullCoverage, changedPathsSet, pathsChangedSinceBaseline, exclusionRules, claimedPaths, ct);

        if (changedFilePaths.Count == 0 && (carriedForwardPaths.Count > 0 || resumeJob is not null))
        {
            return (null, carriedForwardPaths);
        }

        var customSystemMessage = await clientRegistry.GetCustomSystemMessageAsync(job.ClientId, ct);
        var enableMultiPassUnion = await clientRegistry.GetMultiPassUnionEnabledAsync(job.ClientId, ct);
        var includeLinkedItemsInContext = await clientRegistry.GetIncludeLinkedItemsInContextEnabledAsync(job.ClientId, ct);
        var reviewPasses = await clientRegistry.GetReviewPassesAsync(job.ClientId, ct);
        var baselineReasoningLevel = await clientRegistry.GetBaselineReasoningLevelAsync(job.ClientId, ct);
        var captureReasoning = await this.ResolveTenantReasoningCaptureAsync(job.ClientId, ct);

        // The output language is resolved once for the job and carried on the context, so every prose stage of this
        // review states the same language rather than each call inheriting whatever language its own input happened
        // to be in.
        var outputLanguage = await clientRegistry.GetOutputLanguageAsync(job.ClientId, ct);

        // The tenant's per-file limits, resolved once for the job so every stage of this review reads the same
        // numbers whether it runs here or on a runner.
        var tenantReviewLimits = await clientRegistry.GetTenantReviewLimitsAsync(job.ClientId, ct) ?? TenantReviewLimits.None;

        var workspacePreparation = preparedWorkspace;

        if (!workspacePreparation.Succeeded)
        {
            var failure = workspacePreparation.Failure;
            throw new InvalidOperationException($"Local review workspace preparation failed at stage '{failure?.Stage}' ({failure?.Code}): {failure?.Message}");
        }

        await this.RecordWorkspaceProtocolAsync(job, workspacePreparation, ct);

        var reviewTools = reviewContextToolsFactory.Create(
            new ReviewContextToolsRequest(
                job.CodeReviewReference,
                pr.SourceBranch,
                job.IterationId,
                job.ClientId,
                job.ProCursorSourceScopeMode == ProCursorSourceScopeMode.SelectedSources
                    ? job.ProCursorSourceIds
                    : null,
                job.OrganizationUrl,
                pr.TargetBranch,
                pr.ChangedFiles.Select(ChangedPathSnapshot.FromChangedFile).ToList().AsReadOnly(),
                MaxFileSizeBytes: tenantReviewLimits.MaxFileSizeBytes,
                Workspace: workspacePreparation.Workspace,
                WorkspaceLease: workspacePreparation.Workspace?.Lease,
                WorkspaceFailure: workspacePreparation.Failure));
        var fetchedInstructions = await instructionFetcher.FetchAsync(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            pr.TargetBranch,
            job.ClientId,
            ct);
        var relevantInstructions = fetchedInstructions.Count > 0
            ? await instructionEvaluator.EvaluateRelevanceAsync(fetchedInstructions, changedFilePaths, ct)
            : [];

        var systemContext = new ReviewSystemContext(customSystemMessage, relevantInstructions, reviewTools)
        {
            FindingTypeVocabulary = await FindingTypeVocabularyLoader.LoadAsync(findingTypeVocabularyProvider, job.ClientId, logger, ct),
            DefaultReviewChatClient = chatClient,
            DefaultReviewModelId = job.AiModel,
            LogicalModelName = defaultReviewLogicalModelName,
            ConfiguredModelId = defaultReviewConfiguredModelId,
            ProviderScope = ProviderSourceIdentity.FromReviewJob(job, providerRegistry.GetSourceIdentityPolicy(job.Provider)).Value,
            SourceConnectionId = await this.ResolveModelEvidenceSourceConnectionAsync(job, ct),
            RuntimeConnectionId = job.AiConnectionId,
            RuntimeCapabilities = runtimeCapabilities,
            EnableMultiPassUnion = enableMultiPassUnion,
            GroupFileReviews = job.GroupFileReviews,
            GroupFileReviewMaxInputTokens = job.GroupFileReviewMaxInputTokens,
            IncludeLinkedItemsInContext = includeLinkedItemsInContext,
            ReviewPasses = reviewPasses,
            BaselineReasoningLevel = baselineReasoningLevel,
            ExclusionRules = exclusionRules,
            ModelId = job.AiModel,
            ProtocolRecorder = protocolRecorder,
            Temperature = job.ReviewTemperature,
            PromptOverrides = await LoadPromptOverridesAsync(job.ClientId, promptOverrideService, logger, ct),
            ReviewWorkspace = workspacePreparation.Workspace,
            OutputLanguage = outputLanguage,
            CaptureReasoning = captureReasoning,
            MaxFileSizeBytes = tenantReviewLimits.MaxFileSizeBytes,
            MaxStructuralParseBytes = tenantReviewLimits.MaxStructuralParseBytes,
        };

        return (systemContext, carriedForwardPaths);
    }

    // Reasoning can contain verbatim source, so the tenant owning the job's client decides whether it is written
    // into the protocol. Resolved once per job and carried on the context, because the installation options are a
    // process singleton and two tenants' jobs run in the same process. A tenant that states no policy, and a
    // wiring that composes no policy provider, leave the value unstated: the installation switch then decides
    // where the reasoning summary is requested and where the turn is recorded.
    private async Task<bool?> ResolveTenantReasoningCaptureAsync(Guid clientId, CancellationToken ct)
    {
        if (reasoningCapturePolicies is null)
        {
            return null;
        }

        return (await reasoningCapturePolicies.GetForClientAsync(clientId, ct)).AsOverride();
    }

    // Discovers the work items / issues linked to the pull request (when the client opted in) and attaches a
    // bounded, deduplicated summary to the PullRequest so it renders into the review prompt. Fail-soft: any
    // discovery error leaves the review to proceed without linked-item context. Never logs item titles/bodies.
    private async Task<PullRequest> AttachLinkedItemsAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext systemContext,
        CancellationToken ct)
    {
        if (!systemContext.IncludeLinkedItemsInContext)
        {
            return pr;
        }

        try
        {
            var provider = providerRegistry.GetLinkedItemProvider(job.Provider);
            var discovered = await provider.DiscoverLinkedItemsAsync(job.ClientId, pr, ct);
            var bounded = LinkedItemContextBounding.Bound(
                discovered,
                this._opts.MaxLinkedItemsInContext,
                this._opts.MaxLinkedItemDescriptionChars,
                out var droppedCount);

            if (bounded.Count == 0)
            {
                return pr;
            }

            LogLinkedItemsAttached(logger, job.Id, discovered.Count, bounded.Count, droppedCount);
            return pr with { LinkedItems = bounded };
        }
        catch (Exception ex)
        {
            LogLinkedItemsSkipped(logger, job.Id, ex);
            return pr;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Attached linked items to the review context for job {JobId}: {DiscoveredCount} discovered, {InjectedCount} injected, {DroppedCount} dropped by cap.")]
    private static partial void LogLinkedItemsAttached(
        ILogger logger,
        Guid jobId,
        int discoveredCount,
        int injectedCount,
        int droppedCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Linked-item discovery unavailable for job {JobId}; proceeding without linked-item context.")]
    private static partial void LogLinkedItemsSkipped(ILogger logger, Guid jobId, Exception ex);

    // The paths that changed between the head of the baseline and the reviewed head, or null when the workspace
    // cannot compare the two revisions or the baseline has no recorded head.
    private static async Task<IReadOnlySet<string>?> LoadPathsChangedSinceAsync(
        IReviewRepositoryWorkspace? workspace,
        ReviewJob baselineJob,
        CancellationToken ct)
    {
        return workspace is null || string.IsNullOrWhiteSpace(baselineJob.RevisionHeadSha)
            ? null
            : await workspace.GetPathsChangedSinceAsync(baselineJob.RevisionHeadSha, ct);
    }

    // Fetches the repository exclusion rules for the review target branch. IRepositoryExclusionFetcher is
    // contractually non-throwing and returns defaults on failure; the catch is belt-and-suspenders.
    private async Task<ReviewExclusionRules> FetchExclusionRulesAsync(ReviewJob job, PullRequest pr, CancellationToken ct)
    {
        try
        {
            return await exclusionFetcher.FetchAsync(
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                pr.TargetBranch,
                job.ClientId,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch exclusion rules for job {JobId}; using defaults", job.Id);
            return ReviewExclusionRules.Default;
        }
    }

    private async Task RecordWorkspaceProtocolAsync(
        ReviewJob job,
        ReviewRepositoryWorkspacePreparationResult workspacePreparation,
        CancellationToken ct)
    {
        if (!workspacePreparation.Succeeded && workspacePreparation.Failure is null)
        {
            return;
        }

        if (protocolRecorder is null)
        {
            return;
        }

        var protocolId = jobs.GetById(job.Id)?.Protocols
            .OrderByDescending(protocol => protocol.StartedAt)
            .FirstOrDefault()?.Id;
        if (!protocolId.HasValue)
        {
            return;
        }

        if (workspacePreparation.Workspace is not null)
        {
            var details = JsonSerializer.Serialize(
                new
                {
                    attempted = true,
                    prepared = true,
                    fallbackApplied = false,
                    workspaceKey = workspacePreparation.Workspace.Lease.WorkspaceKey,
                });
            await protocolRecorder.RecordReviewStrategyEventAsync(
                protocolId.Value,
                LocalWorkspacePreparedEventName,
                details,
                details,
                null,
                ct);
            return;
        }

        if (workspacePreparation.Failure is not null)
        {
            var failureDetails = JsonSerializer.Serialize(
                new
                {
                    attempted = true,
                    prepared = false,
                    fallbackApplied = true,
                    stage = workspacePreparation.Failure.Stage,
                    code = workspacePreparation.Failure.Code,
                    message = workspacePreparation.Failure.Message,
                });
            await protocolRecorder.RecordReviewStrategyEventAsync(
                protocolId.Value,
                LocalWorkspaceFailedEventName,
                failureDetails,
                failureDetails,
                null,
                ct);
            await protocolRecorder.RecordReviewStrategyEventAsync(
                protocolId.Value,
                LocalWorkspaceFallbackAppliedEventName,
                failureDetails,
                failureDetails,
                null,
                ct);
        }
    }

    // T075: Dispatch the file-by-file review and merge carry-forward paths into the result.
    private async Task<ReviewResult> DispatchFileReviewAsync(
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
            if (timeLimits is not null)
            {
                systemContext.TimeLimit = ReviewTimeLimit.Start(await timeLimits.ReadAsync(job.Id, ct));
            }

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

    private async Task HandlePartialReviewFailureAsync(
        ReviewJob job,
        PullRequest? pr,
        PartialReviewFailureException ex,
        CancellationToken ct)
    {
        LogPartialReviewFailure(logger, job.Id, ex.FailedCount, ex.TotalCount);

        job.RetryCount++;
        await jobs.UpdateRetryCountAsync(job.Id, job.RetryCount, ct);

        if (job.RetryCount >= this._opts.MaxFileReviewRetries)
        {
            // When no file was reviewed, ProPR has no review to report. A published summary would read as a review that
            // found nothing, so ProPR publishes nothing and fails the job. The error message lists the files whose
            // review failed, and the failed job can be restarted once the cause is fixed.
            if (ex.ReviewedFileCount == 0)
            {
                LogNoFileReviewed(logger, job.Id, ex.FailedCount);
                await jobs.SetFailedAsync(
                    job.Id,
                    $"Max retries reached. No file was reviewed, so ProPR published nothing on the pull request. {ex.Message}",
                    ct);
                return;
            }

            // On the final retry, post the partial result of the files that were reviewed, so their findings are not
            // discarded. The partial result carries the files whose review failed, and ProPR lists them in the
            // published summary.
            if (ex.PartialResult is { } partial &&
                (!string.IsNullOrWhiteSpace(partial.Summary) || partial.Comments.Count > 0))
            {
                var reviewerContext = await this.ResolveReviewerAsync(job, ct);
                try
                {
                    await this.PublishReviewResultAsync(
                        job,
                        pr ?? new PullRequest(
                            job.OrganizationUrl,
                            job.ProjectId,
                            job.RepositoryId,
                            job.RepositoryId,
                            job.PullRequestId,
                            job.IterationId,
                            string.Empty,
                            null,
                            string.Empty,
                            string.Empty,
                            [],
                            ExistingThreads: pr?.ExistingThreads),
                        partial,
                        null,
                        ct);
                    return;
                }
                catch (Exception postEx)
                {
                    LogReviewFailed(logger, job.Id, postEx);
                }
            }

            await jobs.SetFailedAsync(job.Id, $"Max retries reached. {ex.Message}", ct);
        }
        else
        {
            // Re-queue the job so the worker picks it up again without waiting for a restart.
            // FileByFileReviewOrchestrator skips already-completed file results on the next pass.
            await jobs.TryTransitionAsync(job.Id, JobStatus.Processing, JobStatus.Pending, ct);
        }
    }

    private async Task RecordPostingDiagnosticsAsync(
        Guid protocolId,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        CancellationToken ct)
    {
        var summaryDetails = JsonSerializer.Serialize(
            new
            {
                candidateCount = diagnostics.CandidateCount,
                postedCount = diagnostics.PostedCount,
                placedInSummaryCount = diagnostics.PlacedInSummaryCount,
                suppressedCount = diagnostics.SuppressedCount,
                failedCount = diagnostics.FailedCount,
                suppressionReasons = diagnostics.SuppressionReasons,
                consideredOpenThreads = diagnostics.ConsideredOpenThreads,
                consideredResolvedThreads = diagnostics.ConsideredResolvedThreads,
                usedFallbackChecks = diagnostics.UsedFallbackChecks,
                carriedForwardCandidatesSkipped = diagnostics.CarriedForwardCandidatesSkipped,
            });

        await protocolRecorder.RecordDedupEventAsync(protocolId, "dedup_summary", summaryDetails, null, ct);

        await this.RecordPostingFailuresAsync(protocolId, diagnostics, ct);

        if (!diagnostics.IsDegraded)
        {
            return;
        }

        var degradedModeDetails = JsonSerializer.Serialize(
            new
            {
                cause = diagnostics.DegradedCause ?? "Duplicate protection ran in degraded mode.",
                degradedComponents = diagnostics.DegradedComponents,
                fallbackChecks = diagnostics.FallbackChecks,
                affectedCandidateCount = diagnostics.AffectedCandidateCount,
                reviewContinued = true,
            });

        await protocolRecorder.RecordDedupEventAsync(protocolId, "dedup_degraded_mode", degradedModeDetails, null, ct);
    }

    /// <summary>
    ///     Records each finding the pass withheld, with what it matched and how closely.
    /// </summary>
    /// <remarks>
    ///     A suppressed duplicate is kept rather than dropped, so it has to be visible somewhere. The counts in
    ///     the summary event say how many were withheld; this says which ones and on what evidence, which
    ///     makes a badly chosen similarity threshold detectable after the fact instead of invisible.
    /// </remarks>
    /// <summary>
    ///     Maps each position in the list handed to the poster back to its position in the persisted result.
    /// </summary>
    /// <remarks>
    ///     The poster stamps the ordinal it saw, which indexes the published list; everything that later joins
    ///     to a finding, the persisted result and the insight records alike, indexes the unfiltered one. When
    ///     the minimum-severity filter drops nothing the two agree, and when it drops anything they do not, so
    ///     the translation happens once here rather than being assumed away.
    /// </remarks>
    private async Task RecordSuppressedFindingsAsync(
        Guid protocolId,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        IReadOnlyList<int> publishedToPersistedOrdinal,
        CancellationToken ct)
    {
        if (diagnostics.SuppressedFindings.Count == 0 && diagnostics.PostedFindingNearMisses.Count == 0)
        {
            return;
        }

        var details = JsonSerializer.Serialize(
            new
            {
                suppressedCount = diagnostics.SuppressedFindings.Count,

                // The findings that came closest without being withheld, so the threshold can be judged from
                // both sides of the line rather than only from the decisions it produced.
                nearMissCount = diagnostics.PostedFindingNearMisses.Count,
                nearMisses = diagnostics.PostedFindingNearMisses.Select(finding => new
                    {
                        ordinal = finding.Ordinal >= 0 && finding.Ordinal < publishedToPersistedOrdinal.Count
                            ? publishedToPersistedOrdinal[finding.Ordinal]
                            : finding.Ordinal,
                        filePath = finding.FilePath,
                        lineNumber = finding.LineNumber,
                        matchedProviderThreadId = finding.MatchedProviderThreadId,
                        matchScore = finding.MatchScore,
                    })
                    .ToList(),
                findings = diagnostics.SuppressedFindings.Select(finding => new
                    {
                        ordinal = finding.Ordinal >= 0 && finding.Ordinal < publishedToPersistedOrdinal.Count
                            ? publishedToPersistedOrdinal[finding.Ordinal]
                            : finding.Ordinal,
                        filePath = finding.FilePath,
                        lineNumber = finding.LineNumber,
                        reasonCode = finding.ReasonCode,
                        matchedProviderThreadId = finding.MatchedProviderThreadId,
                        matchScore = finding.MatchScore,
                    })
                    .ToList(),
            });

        await protocolRecorder.RecordDedupEventAsync(protocolId, "dedup_suppressed_findings", details, null, ct);
    }

    private async Task RecordPostingFailuresAsync(
        Guid protocolId,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        CancellationToken ct)
    {
        foreach (var failure in diagnostics.PostingFailures)
        {
            var failureDetails = JsonSerializer.Serialize(
                new
                {
                    threadKind = failure.ThreadKind,
                    filePath = failure.FilePath,
                    line = failure.Line,
                });

            await protocolRecorder.RecordPublicationEventAsync(
                protocolId,
                "publication_thread_post_failed",
                failureDetails,
                failure.Error,
                ct);
        }
    }

    /// <summary>
    ///     Returns where this job's review can be read in ProPR, or <see langword="null" /> when the installation
    ///     has no configured public address.
    /// </summary>
    /// <remarks>
    ///     The job protocol view lists every finding the review produced, including the ones publication held
    ///     back, each carrying its severity and its scope label. That makes it the page that answers what a
    ///     withheld-findings note raises, and it needs only the job id, so the link cannot be built wrong.
    /// </remarks>
    private Uri? TryBuildReviewRecordLink(Guid jobId)
    {
        // Read lazily: the options are optional here, and an installation that never configured a public
        // address publishes the counts without a link rather than guessing a host.
        var uiOrigin = publicApplicationOptions?.Value.UiOrigin;

        return Uri.TryCreate(uiOrigin, UriKind.Absolute, out var origin)
            ? new Uri(origin, $"/jobs/{jobId.ToString("D", CultureInfo.InvariantCulture)}/protocol")
            : null;
    }

    private async Task RecordWithheldFindingsAsync(
        Guid protocolId,
        AppliedReviewPublicationPolicy policy,
        CancellationToken ct)
    {
        // Also recorded when nothing was withheld but findings reached publication unclassified. That case is
        // how the out-of-scope rule would fail silently: it holds nothing back, which is indistinguishable from
        // a pull request that had nothing out of scope unless the unjudged findings are counted somewhere.
        if (!policy.AnythingWithheld && policy.ListedInSummary == 0 && policy.PublishedWithoutScopeClassification == 0
            && policy.RestatementsNotPosted == 0)
        {
            return;
        }

        var details = JsonSerializer.Serialize(
            new
            {
                withheldCount = policy.WithheldTotal,
                belowMinimumSeverity = policy.WithheldBelowMinimumSeverity,
                belowMinimumRisk = policy.WithheldBelowMinimumRisk,
                findingType = policy.WithheldFindingType,
                outsideChangedLines = policy.WithheldOutsideChangedLines,
                aboveLimit = policy.WithheldAboveLimit,
                listedInSummary = policy.ListedInSummary,
                publishedWithoutScopeClassification = policy.PublishedWithoutScopeClassification,
                restatementsNotPosted = policy.RestatementsNotPosted,
            });

        await protocolRecorder.RecordPublicationEventAsync(
            protocolId,
            "publication_withheld_findings",
            details,
            null,
            ct);
    }

    // For each thread just posted whose finding severity the client marked for auto-resolution, posts an explanatory
    // reply and resolves the thread. Provider-neutral and best-effort: a provider without resolution support, a thread
    // whose id/anchor the adapter did not surface, or a single failed resolve never fails the review job.
    /// <summary>
    ///     Auto-resolves the threads this pass posted whose findings are all at or below the client's
    ///     auto-resolve severities, and adds the provider thread ids it actually closed to
    ///     <paramref name="autoResolvedThreadIds" />.
    /// </summary>
    /// <remarks>
    ///     The set is what lets the posted-finding index record that ProPR closed a thread itself.
    ///     At the provider that is indistinguishable from a reviewer's fix, and the two must lead to opposite
    ///     suppression decisions. Only threads whose status update succeeded are reported, so a thread left
    ///     active by a failed update is not later treated as one ProPR closed. The caller owns the set, so the
    ///     threads resolved before a stop are known when the stop ends the publication.
    /// </remarks>
    private async Task AutoResolvePostedThreadsAsync(
        ReviewJob job,
        ReviewResult publishResult,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        ISet<string> autoResolvedThreadIds,
        Func<CancellationToken, Task> beforeProviderWrite,
        CancellationToken ct)
    {
        if (diagnostics.PostedComments.Count == 0)
        {
            return;
        }

        var autoResolveSeverities = await clientRegistry.GetAutoResolveSeveritiesAsync(job.ClientId, ct);
        if (autoResolveSeverities is not { Count: > 0 })
        {
            return;
        }

        var autoResolveSet = autoResolveSeverities.ToHashSet();

        // Anchor (file, line) -> the severities of every finding published there. A posted thread is auto-resolved
        // only when EVERY finding at its anchor is in the configured set, so a higher-severity finding that shares a
        // line is never resolved by mistake. Keyed case-insensitively on the path, matching how paths are compared
        // elsewhere in the review pipeline.
        var severitiesByAnchor = publishResult.Comments
            .Where(comment => !string.IsNullOrWhiteSpace(comment.FilePath) && comment.LineNumber.HasValue)
            .GroupBy(comment => BuildAnchorKey(comment.FilePath!, comment.LineNumber!.Value), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Select(comment => comment.Severity).ToHashSet(),
                StringComparer.OrdinalIgnoreCase);

        IReviewThreadReplyPublisher replyPublisher;
        IReviewThreadStatusWriter statusWriter;
        try
        {
            replyPublisher = providerRegistry.GetReviewThreadReplyPublisher(job.Provider);
            statusWriter = providerRegistry.GetReviewThreadStatusWriter(job.Provider);
        }
        catch (Exception ex)
        {
            // The client configured auto-resolve but this provider has no thread-resolution adapter (only Azure
            // DevOps registers one today). Log so the no-op is visible, then degrade without failing the job.
            LogAutoResolveUnsupported(logger, job.Provider, job.Id, ex);
            return;
        }

        var resolvedThreadIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var posted in diagnostics.PostedComments)
        {
            if (string.IsNullOrWhiteSpace(posted.ProviderThreadId)
                || string.IsNullOrWhiteSpace(posted.FilePath)
                || posted.Line is not > 0)
            {
                continue;
            }

            // A single created thread can surface more than one comment ref (all sharing its thread id); resolve
            // each thread at most once so the note and status update are not posted repeatedly.
            if (!resolvedThreadIds.Add(posted.ProviderThreadId))
            {
                continue;
            }

            if (!severitiesByAnchor.TryGetValue(BuildAnchorKey(posted.FilePath, posted.Line.Value), out var severities)
                || !severities.All(autoResolveSet.Contains))
            {
                continue;
            }

            var thread = new ReviewThreadRef(
                job.CodeReviewReference,
                posted.ProviderThreadId,
                posted.FilePath,
                posted.Line,
                isReviewerOwned: true);

            // The checks run outside the per-thread failure handling below, so a stop ends the publication. One check
            // runs before the resolution and one before its note. A stop stored while the resolution runs therefore
            // leaves the resolved thread without its note, because a stopped job writes nothing more to the provider.
            await beforeProviderWrite(ct);

            try
            {
                // Resolve before posting the note so a failed resolution does not produce a misleading reply.
                await statusWriter.ResolveThreadAsync(job.ClientId, thread, ct);
                autoResolvedThreadIds.Add(posted.ProviderThreadId);
            }
            catch (Exception ex)
            {
                // Never fail the job because a single thread could not be auto-resolved.
                LogAutoResolveThreadFailed(logger, posted.ProviderThreadId, job.Id, ex);
                continue;
            }

            await beforeProviderWrite(ct);

            try
            {
                var noteCommentId = await replyPublisher.ReplyAsync(job.ClientId, thread, AutoResolvedNote, ct);
                await this.RecordPostedReplyOriginAsync(job, thread.ExternalThreadId, noteCommentId, ct);
            }
            catch (Exception ex)
            {
                LogAutoResolveThreadFailed(logger, posted.ProviderThreadId, job.Id, ex);
            }
        }
    }

    // Canonical case-insensitive key for a comment's (file, line) anchor, so a posted thread ref matches the
    // published findings at the same location regardless of path casing.
    private static string BuildAnchorKey(string filePath, int line)
    {
        // Null separator can never appear in a file path, so a path ending in a space or digits can never
        // collide with the line number.
        return $"{NormalizeReviewPath(filePath)}\u0000{line.ToString(CultureInfo.InvariantCulture)}";
    }

    private ReviewResult PrepareResultForPublication(ReviewJob job, PullRequest pr, ReviewResult result)
    {
        var prepared = providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).PrepareResult(pr, result);
        if (prepared.DowngradedCount > 0)
        {
            logger.LogInformation(
                "Downgraded {DowngradedCount} {Provider} inline review comment(s) to overview comments for job {JobId} because the referenced lines were not inserted diff lines.",
                prepared.DowngradedCount, job.Provider, job.Id);
        }

        return prepared.Result;
    }

    private static string NormalizeReviewPath(string path) => ReviewDiffAnchors.NormalizePath(path);

    /// <summary>
    ///     Loads prompt overrides for every known prompt key for the given client.
    ///     Returns an empty dictionary on null service, cancellation, or any exception (graceful degradation).
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, string>> LoadPromptOverridesAsync(
        Guid clientId,
        IPromptOverrideService? service,
        ILogger logger,
        CancellationToken ct)
    {
        if (service is null)
        {
            return new Dictionary<string, string>();
        }

        try
        {
            var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in PromptOverride.ValidPromptKeys)
            {
                var text = await service.GetOverrideAsync(clientId, null, key, ct);
                if (text is not null)
                {
                    overrides[key] = text;
                }
            }

            return overrides;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to load prompt overrides for client {ClientId}; review will proceed with global defaults",
                clientId);
            return new Dictionary<string, string>();
        }
    }

    /// <summary>
    ///     Records the revision this review examined, and nothing else. The per-thread counters belong to the
    ///     thread pass, which is the only thing that answers or resolves a thread.
    /// </summary>
    private async Task SaveScanAsync(ReviewJob job, CancellationToken ct)
    {
        try
        {
            var iterationKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);
            await prScanRepository.SetReviewWatermarkAsync(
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

    /// <summary>
    ///     Measures what this review would take on and refuses it when a bound the client set is exceeded. The
    ///     job ends without a model call, carries the reason, and the reason is posted on the pull request.
    ///     Returns whether the review was refused.
    /// </summary>
    private async Task<bool> RefuseOversizedReviewAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext systemContext,
        IReadOnlyList<string> carriedForwardPaths,
        CancellationToken ct)
    {
        var policy = await clientRegistry.GetReviewAdmissionPolicyAsync(job.ClientId, ct) ?? ReviewAdmissionPolicy.None;
        if (!policy.AnyDiffBoundConfigured)
        {
            return false;
        }

        var carriedForward = new HashSet<string>(carriedForwardPaths, StringComparer.OrdinalIgnoreCase);
        var toReview = pr.ChangedFiles
            .Where(file => !systemContext.ExclusionRules.Matches(file.Path) && !carriedForward.Contains(file.Path))
            .ToList();

        var measurement = new ReviewAdmissionMeasurement(
            toReview.Count,
            toReview.Sum(file => ReviewDiffProcessor.CountChangedLines(file.UnifiedDiff)),
            // The bound is on bytes, and a diff is sent as UTF-8, so the count is of UTF-8 bytes. A string's
            // length counts UTF-16 code units, which under-reports every diff carrying a non-ASCII character.
            toReview.Sum(file => (long)Encoding.UTF8.GetByteCount(file.UnifiedDiff ?? string.Empty)));

        var decision = ReviewAdmissionEvaluator.Evaluate(policy, measurement, DateTimeOffset.UtcNow);
        if (decision.Outcome != ReviewAdmissionOutcome.Refuse)
        {
            return false;
        }

        // The refusal is recorded before the notice goes out, so a provider that refuses the comment leaves a
        // job that still says why it did not run. The store answers whether this call was the one that refused
        // the job, which keeps a re-dispatch of the same revision from posting a second notice.
        if (await jobs.SetAdmissionRefusedAsync(job.Id, decision.Reason!, policy.Fingerprint, ct) && admissionNotice is not null)
        {
            await admissionNotice.PostAsync(job, decision.Reason!, pr.ExistingThreads, ct);
        }

        LogReviewRefusedBySize(logger, job.Id, job.PullRequestId, decision.Reason!);
        return true;
    }

    /// <summary>
    ///     Refuses a job whose repository passed the client's repository-size bound while workspace
    ///     preparation was transferring it. The job ends without a model call, carries the reason, and the
    ///     reason is posted on the pull request.
    /// </summary>
    /// <param name="job">The refused job.</param>
    /// <param name="breach">The size measured when the transfer was stopped, and the bound it passed.</param>
    /// <param name="ct">The cancellation token.</param>
    private async Task RefuseOversizedRepositoryAsync(ReviewJob job, ReviewRepositorySizeBreach breach, CancellationToken ct)
    {
        var decision = ReviewAdmissionEvaluator.RefuseOversizedRepository(breach.MeasuredMegabytes, breach.LimitMegabytes);

        // The breach carries the measured size and the limit only, so the client's bounds are read here. The
        // refusal records the bounds it was decided under. An automatic trigger compares them with the client's
        // current bounds before it reviews this head again.
        var policy = await clientRegistry.GetReviewAdmissionPolicyAsync(job.ClientId, ct) ?? ReviewAdmissionPolicy.None;

        // The refusal is recorded before the notice goes out, so a provider that refuses the comment leaves a
        // job that still says why it did not run. The store answers whether this call was the one that refused
        // the job, which keeps a re-dispatch of the same revision from posting a second notice.
        if (await jobs.SetAdmissionRefusedAsync(job.Id, decision.Reason!, policy.Fingerprint, ct) && admissionNotice is not null)
        {
            // Preparation is stopped before the pull request is fetched, so there are no threads to reply into.
            await admissionNotice.PostAsync(job, decision.Reason!, existingThreads: null, ct);
        }

        LogReviewRefusedBySize(logger, job.Id, job.PullRequestId, decision.Reason!);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Review job {JobId} for pull request {PullRequestId} was refused before it started: {Reason}")]
    private static partial void LogReviewRefusedBySize(ILogger logger, Guid jobId, int pullRequestId, string reason);

    // A review is published under the account the pull request fetch authenticated as. When the fetch returned no
    // account, the review is published under the fallback identity, which is named by the key of the connection, and
    // ProPR logs a warning so that an operator can check the connection. The heading of the review summary is the same
    // for both identities.
    private ReviewerIdentity ResolvePublicationIdentity(ReviewJob job, PullRequest pr)
    {
        var account = !string.IsNullOrWhiteSpace(pr.AuthorizedIdentityName)
            ? pr.AuthorizedIdentityName
            : pr.AuthorizedIdentityId?.ToString("D");
        if (account is null)
        {
            var fallback = FallbackPublicationIdentity.For(job);
            LogPublicationIdentityUnknown(logger, job.Id, job.PullRequestId, fallback.Login, job.Provider);
            return fallback;
        }

        var isBot = providerRegistry.GetIdentityPolicy(job.Provider).IsPublicationBot(account);
        return new ReviewerIdentity(job.ProviderHost, account, account, account, isBot);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Review job {JobId} is published on pull request {PullRequestId} under the connection key {ConnectionKey}, because the {Provider} fetch of the pull request returned no account for the connection")]
    private static partial void LogPublicationIdentityUnknown(ILogger logger, Guid jobId, int pullRequestId, string connectionKey, ScmProvider provider);

    private ReviewPublicationContext BuildPublicationContext(
        ReviewJob job, PullRequest pr, ReviewRevision revision, ReviewerIdentity publicationIdentity, int? compareToIterationId) =>
        new(
            job.CodeReviewReference, revision, publicationIdentity, pr.ExistingThreads ?? [],
            providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).CreatePublicationContext(compareToIterationId));

    private async Task<ReviewRevision> ResolvePublicationReviewRevisionAsync(ReviewJob job, CancellationToken ct)
    {
        var reviewRevision = job.ReviewRevisionReference;
        if (providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).RequiresLiveRevisionRefresh(reviewRevision))
        {
            var latestRevision = await providerRegistry
                .GetCodeReviewQueryService(job.Provider)
                .GetLatestRevisionAsync(job.ClientId, job.CodeReviewReference, ct);

            if (latestRevision is not null)
            {
                logger.LogInformation(
                    "Refreshed invalid or missing review revision before publication for job {JobId} and provider {Provider}.",
                    job.Id,
                    job.Provider);
                return latestRevision;
            }
        }

        return ResolveReviewRevision(job);
    }

    private ReviewRevision ResolveReviewRevision(ReviewJob job) =>
        providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).ResolveStoredRevision(job);

    private sealed record ResolvedReviewerContext(ReviewerIdentity? ConfiguredTriggerReviewer);

    /// <summary>What a completed pipeline hands back: the pull request it reviewed.</summary>
    private sealed record ReviewPipelineResult(PullRequest PullRequest, bool Completed);

    /// <summary>
    ///     The pull request a pipeline run hands to the file reviews. The run sets it before the file reviews start,
    ///     so the handler of a failure of the file reviews can read it after the run ended with an exception.
    /// </summary>
    private sealed class ReviewedPullRequest
    {
        public PullRequest? PullRequest { get; set; }
    }
}
