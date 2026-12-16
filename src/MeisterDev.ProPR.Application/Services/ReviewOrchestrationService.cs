// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Coordinates a review job from start to end: it checks that the provider is enabled, reads the settings of the
///     client, resolves the chat runtime, opens the budget and execution scopes, runs the review pipeline and decides
///     how the job ends after a skip, a refusal, a stop, a budget cut, a partial failure or a completed publication.
/// </summary>
/// <remarks>
///     The steps of the pipeline belong to collaborators: <see cref="ReviewPullRequestSource" /> loads the workspace
///     and the pull request, <see cref="ReviewContextBuilder" /> builds the context of the file reviews,
///     <see cref="ReviewAdmissionRefusal" /> refuses a job above a size bound, <see cref="ReviewFileDispatch" /> runs
///     the file reviews, <see cref="ReviewResultPublication" /> publishes the result, and
///     <see cref="ReviewedRevisionRecorder" /> records the reviewed revision.
/// </remarks>
public sealed partial class ReviewOrchestrationService(
    IReviewJobExecutionStore jobs,
    IProviderActivationService providerActivationService,
    IClientRegistry clientRegistry,
    IAiRuntimeResolver aiRuntimeResolver,
    ReviewExecutionScopes executionScopes,
    ReviewJobReuse reuse,
    ReviewPullRequestSource pullRequestSource,
    ReviewerAssignment reviewerAssignment,
    ReviewContextBuilder contextBuilder,
    ReviewAdmissionRefusal admissionRefusal,
    ReviewFileDispatch fileReviews,
    ReviewResultPublication publication,
    ReviewedRevisionRecorder revisions,
    IOptions<AiReviewOptions> options,
    ILogger<ReviewOrchestrationService> logger) : IReviewJobProcessor, IReviewResultPublisher
{
    private readonly AiReviewOptions _opts = options.Value;

    /// <summary>Processes the given review job end-to-end.</summary>
    public async Task ProcessAsync(ReviewJob job, CancellationToken ct)
    {
        if (!await providerActivationService.IsEnabledAsync(job.Provider, ct))
        {
            await jobs.SetFailedAsync(
                job.Id,
                "The provider family is currently disabled by system administration.",
                ct);
            return;
        }

        // The settings of the client apply from the start of the job, so every stage of the review and the publication
        // work with the same values. The publication reads the posting switch again before it posts.
        var settings = await clientRegistry.GetReviewSettingsAsync(job.ClientId, ct) ?? ClientReviewSettings.Default;

        // The configured trigger reviewer is offered to the provider as a reviewer on the pull request. It decides
        // nothing about which threads are ProPR's.
        var reviewer = await reviewerAssignment.ResolveConfiguredReviewerAsync(job, ct);

        var resolvedReviewRuntime = await this.ResolveAiConnectionAsync(job, ct);
        if (resolvedReviewRuntime is null)
        {
            return;
        }

        // The budget scope and the execution scope stay open until the job ends, the watermark included. Both are
        // AsyncLocal values, and an awaited method restores the context of its caller when it returns, so this method
        // enters them itself with the synchronous Enter: only then do the model calls of the pipeline run in them.
        using var scopes = await executionScopes.CreateAsync(job, ct);
        scopes.Enter();

        ReviewPipelineResult? pipelineResult = null;

        // A failure of the file reviews ends the pipeline with an exception, which carries the partial result but not
        // the pull request. The pipeline records the pull request it reviews here, and the failure handler publishes
        // the partial result against it.
        var reviewedPullRequest = new ReviewedPullRequest();

        try
        {
            pipelineResult = await this.RunReviewPipelineAsync(
                job,
                settings,
                reviewedPullRequest,
                reviewer,
                resolvedReviewRuntime,
                ct);
        }
        catch (BudgetHardCapReachedException ex)
        {
            // A refusal relayed from the control plane names the cap condition without carrying the cap, and
            // the scope this replica holds then names it. The job is finalised as budget-exceeded either way,
            // because a retry of it meets the same cap.
            await executionScopes.EndOnBudgetAsync(job, ex.ResolveBreach(scopes.Budget?.TrippedBreach), ct);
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
            if (await executionScopes.TryEndOnTrippedBudgetAsync(job, scopes, ct))
            {
                return;
            }

            if (scopes.StopRequested)
            {
                LogExecutionStopped(logger, job.Id, scopes.StopMessage);
                return;
            }

            await this.HandlePartialReviewFailureAsync(job, settings, reviewedPullRequest.PullRequest, ex, ct);
            return;
        }
        catch (Exception ex)
        {
            if (await executionScopes.TryEndOnTrippedBudgetAsync(job, scopes, ct))
            {
                return;
            }

            // A stop surfaces here wrapped, or as the cancellation the lease heartbeat raises once it reads the
            // stopped status. Either way the job is stopped, not failed.
            if (scopes.StopRequested)
            {
                LogExecutionStopped(logger, job.Id, scopes.StopMessage);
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
        await executionScopes.PublishIncrementSoftCapEventAsync(job, scopes, ct);

        // The watermark moves only for a job that the store completed. A stop stored before the publication mark, a stop
        // that ended the publication and a stop that made the store refuse the completion keep the job from completing,
        // and the watermark then stays where it was, as for a stop that the lease heartbeat reports. The publication
        // returns the answer of the store, so no status read is needed here, and a failed read cannot move the watermark
        // of a job that did not complete.
        if (pipelineResult is { Completed: true })
        {
            await revisions.SaveWatermarkAsync(job, ct);
        }
        else if (pipelineResult is not null)
        {
            LogWatermarkKeptForUncompletedJob(logger, job.Id);
        }
    }

    private async Task<ReviewPipelineResult?> RunReviewPipelineAsync(
        ReviewJob job,
        ClientReviewSettings settings,
        ReviewedPullRequest reviewedPullRequest,
        ReviewerIdentity? reviewer,
        ReviewChatRuntime runtime,
        CancellationToken ct)
    {
        LogReviewStarted(logger, job.Id, job.PullRequestId);

        // Delegated to the shared reuse service so the dispatch path adopts what this path adopts. Two
        // implementations of what a review may inherit would let a remote review become a different review.
        var scanState = await reuse.LoadScanStateAsync(job, ct);
        var compareToIterationId = scanState.CompareToIterationId;
        var failedBaselineFilePaths = scanState.FailedBaselineFilePaths;

        // The workspace is prepared before the full content fetch, which uses it. Preparation carries the client's
        // repository-size bound and stops the transfer that passes it, which is reported here as the refusal that
        // bound stands for.
        var workspacePreparation = await pullRequestSource.PrepareWorkspaceAsync(job, settings.Admission, ct);
        if (workspacePreparation.Failure?.RepositorySizeBreach is { } sizeBreach)
        {
            await admissionRefusal.RefuseOversizedRepositoryAsync(job, sizeBreach, settings.Admission, ct);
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
            var pr = await pullRequestSource.FetchAsync(
                job,
                compareToIterationId,
                scanState.CompareToReviewRevision,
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

            // This is the execution-side copy of the rule intake also applies before queueing anything, and the
            // two have to agree: this one deletes the job rather than recording a skip, so a review intake let
            // through would otherwise vanish here with nothing said. A job that carries an explicit request
            // passes both. Without new commits there is nothing to review; a reply is the thread pass's business.
            if (!scanState.IsNewIteration && !job.AllowUnchangedResubmission)
            {
                return await this.SkipAndFinalizeAsync(
                    job,
                    () => LogSkippedNoChange(logger, job.Id, job.PullRequestId),
                    ct);
            }

            await reviewerAssignment.AddOptionalReviewerAsync(job, reviewer, ct);

            var (systemContext, carriedForwardPaths) = await contextBuilder.BuildAsync(
                job,
                pr,
                scanState,
                runtime,
                workspacePreparation,
                settings,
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
            if (await admissionRefusal.RefuseOversizedReviewAsync(job, pr, systemContext, carriedForwardPaths, settings.Admission, ct))
            {
                return null;
            }

            pr = await contextBuilder.AttachLinkedItemsAsync(job, pr, systemContext, ct);

            if (await this.IsJobStoppedAsync(job))
            {
                LogJobCancelledBeforeFileReview(logger, job.Id);
                return null;
            }

            // The partial result of failed file reviews is published against this pull request. Its authorized identity
            // is the account the summary is published under, and its threads are the threads a provider checks for the
            // comments ProPR already posted.
            reviewedPullRequest.PullRequest = pr;
            var result = await fileReviews.ReviewAsync(job, pr, systemContext, runtime.ChatClient, ct);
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

            var completed = await publication.PublishAsync(job, pr, result, publicationCompareToIterationId, settings.Publication, ct);

            // The review archive and the activity of the pull request record completed reviews only, so a publication
            // that a stop ended or whose completion the store refused retains no increment.
            if (completed)
            {
                await revisions.RetainIncrementDiffsAsync(job, pr, ct);
            }

            return new ReviewPipelineResult(pr, completed);
        }
        finally
        {
            await DisposeEarlyWorkspaceAsync(earlyWorkspace, workspacePreparation);
        }
    }

    private async Task<ReviewPipelineResult?> SkipAndFinalizeAsync(
        ReviewJob job,
        Action logSkip,
        CancellationToken ct)
    {
        logSkip();
        await revisions.DeleteSkippedJobAsync(job, ct);
        return null;
    }

    // The status is read from the store. The tracked job keeps the status that this scope loaded, so it does not show a
    // stop or a cancellation that another request or another instance stored.
    private async Task<bool> IsJobStoppedAsync(ReviewJob job)
    {
        return ReviewStopStatuses.Contains(await jobs.GetStatusAsync(job.Id, CancellationToken.None));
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
        var pr = await pullRequestSource.FetchAsync(job, null, null, null, [], ct)
                 ?? throw new InvalidOperationException($"Review job {jobId} cannot be published because its pull request could not be read.");

        result = ReviewSuggestedFixValidator.Bind(result, pr, job.ReviewRevisionReference?.HeadSha);
        var settings = await clientRegistry.GetReviewSettingsAsync(job.ClientId, ct) ?? ClientReviewSettings.Default;
        await publication.PublishAsync(job, pr, result, null, settings.Publication, ct);
    }

    // Resolves the review's chat runtime through the shared resolver. Returns null when it cannot be resolved,
    // having already failed the job with the reason the resolver gave.
    private async Task<ReviewChatRuntime?> ResolveAiConnectionAsync(ReviewJob job, CancellationToken ct)
    {
        try
        {
            var runtime = await aiRuntimeResolver.ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, ct);
            job.SetAiConfig(runtime.Connection.Id, runtime.Model.RemoteModelId, job.ReviewTemperature);
            await jobs.UpdateAiConfigAsync(job.Id, runtime.Connection.Id, runtime.Model.RemoteModelId, ct, job.ReviewTemperature);
            return new ReviewChatRuntime(runtime.ChatClient, runtime.Capabilities, runtime.LogicalModelName, runtime.Model.Id);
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

    private static async Task DisposeEarlyWorkspaceAsync(
        IReviewRepositoryWorkspace? workspace,
        ReviewRepositoryWorkspacePreparationResult preparation)
    {
        if (workspace is not null && preparation.Succeeded)
        {
            await workspace.DisposeAsync();
        }
    }

    private async Task HandlePartialReviewFailureAsync(
        ReviewJob job,
        ClientReviewSettings settings,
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
                // The configured reviewer is read again as on the first attempt, although the publication does not
                // use it.
                _ = await reviewerAssignment.ResolveConfiguredReviewerAsync(job, ct);
                try
                {
                    await publication.PublishAsync(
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
                        settings.Publication,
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
