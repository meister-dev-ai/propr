// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.ExceptionServices;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Threads;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Application.Features.Providers.Identity;

namespace MeisterDev.ProPR.Application.Features.Crawling.Execution.Services;

/// <summary>Owns source-neutral pull-request lifecycle, thread-memory, and review-intake synchronization.</summary>
public sealed class PullRequestSynchronizationService(
    IScmProviderRegistry providerRegistry,
    IJobRepository jobs,
    ILogger<PullRequestSynchronizationService> logger,
    IPullRequestIterationResolver? iterationResolver = null,
    IReviewerThreadStatusFetcher? threadStatusFetcher = null,
    IThreadMemoryService? threadMemoryService = null,
    IReviewPrScanThreadStatusStore? prScanRepository = null,
    IClientRegistry? clientRegistry = null,
    IClientScmConnectionRepository? scmConnectionRepository = null,
    IPullRequestFetcher? pullRequestFetcher = null,
    IReviewArchiveIngestionService? reviewArchiveIngestionService = null,
    IPostedCommentOriginStore? postedCommentOriginStore = null,
    IBlockedPullRequestStore? blockedPullRequestStore = null,
    ICodeInsightDispositionService? codeInsightDispositionService = null,
    ICodeInsightMissHarvester? codeInsightMissHarvester = null,
    ICodeInsightMetricSealer? codeInsightMetricSealer = null,
    ICodeInsightCloseObserver? codeInsightCloseObserver = null,
    ICodeInsightHarvestCoverageRecorder? harvestCoverageRecorder = null,
    IThreadPassJobRepository? threadPassJobs = null,
    IReviewPrScanPendingReviewWriter? prScanPendingReviewWriter = null,
    IDiscussionSynchronizationService? discussions = null,
    IPullRequestReviewSuppressionStore? reviewSuppressionStore = null) : IPullRequestSynchronizationService
{
    private const string ActivationSourceTagName = "pull_request.activation_source";
    private static readonly ActivitySource CrawlingActivitySource = new("MeisterProPR.Crawling", "1.0.0");
    private static readonly Meter CrawlingMeter = new("MeisterDEV.ProPR", "1.0.0");

    private static readonly Counter<long> PullRequestSynchronizationCounter = CrawlingMeter.CreateCounter<long>(
        "meisterpropr_pull_request_synchronizations_total",
        "synchronizations",
        "Total number of shared pull-request synchronization passes triggered by crawl or webhook activation.");

    private static readonly Histogram<double> PullRequestSynchronizationDuration =
        CrawlingMeter.CreateHistogram<double>(
            "meisterpropr_pull_request_synchronization_duration_seconds",
            "s",
            "Duration of shared pull-request synchronization passes.");

    /// <inheritdoc />
    public async Task<PullRequestSynchronizationOutcome> SynchronizeAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct = default)
    {
        var startedAt = Stopwatch.StartNew();
        using var activity = CrawlingActivitySource.StartActivity("pull_request.synchronize");
        activity?.SetTag(ActivationSourceTagName, request.ActivationSource.ToString().ToLowerInvariant());
        activity?.SetTag("pull_request.provider", request.Provider.ToString().ToLowerInvariant());
        activity?.SetTag("pull_request.status", request.PullRequestStatus.ToString().ToLowerInvariant());
        activity?.SetTag("pull_request.id", request.PullRequestId);
        activity?.SetTag("pull_request.repository_id", request.RepositoryId);
        activity?.SetTag("pull_request.allow_review_submission", request.AllowReviewSubmission);

        try
        {
            PullRequestSynchronizationOutcome outcome;

            if (request.PullRequestStatus != PrStatus.Active)
            {
                outcome = await this.SynchronizeLifecycleAsync(request, ct);
                return CompleteOutcome(activity, startedAt, request, outcome);
            }

            if (request.DiscussionOnly && discussions is not null)
            {
                var observed = await this.TryObserveDiscussionsAsync(request, ct);
                var liveRequest = ApplyObservation(request, observed);
                var existingScan = await this.TryGetScanAsync(liveRequest, ct);
                if (existingScan is not null)
                {
                    liveRequest = liveRequest with
                    {
                        ProviderScopePath = existingScan.OrganizationUrl,
                        ProviderProjectKey = existingScan.ProjectId, RepositoryId = existingScan.RepositoryId
                    };
                }

                if (liveRequest.PullRequestStatus != PrStatus.Active)
                {
                    return CompleteOutcome(activity, startedAt, liveRequest, await this.SynchronizeLifecycleAsync(liveRequest, ct, observed));
                }

                if (observed.ObservedPullRequestStatus != PrStatus.Active || observed.ReadFailure is not null ||
                    ReviewRevisionKeys.TryGetStoredKey(observed.ObservedReviewRevision) is null)
                {
                    return CompleteOutcome(
                        activity, startedAt, liveRequest, new(
                            PullRequestSynchronizationReviewDecision.None,
                            PullRequestSynchronizationLifecycleDecision.None,
                            ["Discussion evidence or the current review revision is unavailable; review admission remains pending."])
                        {
                            DiscussionUnavailable = observed.ReadFailure is not null,
                        });
                }

                if (blockedPullRequestStore is not null && (await blockedPullRequestStore.IsBlockedAsync(
                                                                liveRequest.ClientId,
                                                                liveRequest.ProviderScopePath, liveRequest.ProviderProjectKey, liveRequest.RepositoryId,
                                                                liveRequest.PullRequestId, ct) ||
                                                            await blockedPullRequestStore.IsBlockedByProviderCoordinatesAsync(
                                                                liveRequest.ClientId, liveRequest.Provider,
                                                                liveRequest.ProviderScopePath, liveRequest.ProviderProjectKey, liveRequest.RepositoryId,
                                                                liveRequest.PullRequestId, ct)))
                {
                    return CompleteOutcome(
                        activity, startedAt, liveRequest, new(
                            PullRequestSynchronizationReviewDecision.None,
                            PullRequestSynchronizationLifecycleDecision.None,
                            ["Discussion evidence was refreshed; the pull request remains blocked from review processing."]));
                }

                var onlySuppression = await this.EvaluateSuppressionAsync(liveRequest, ct);
                if (onlySuppression is not null)
                {
                    return CompleteOutcome(activity, startedAt, liveRequest, onlySuppression);
                }

                var onlyStatuses = new ReviewerThreadStatusSnapshot(liveRequest, new ThreadOwnershipSnapshot(this, liveRequest), observed);
                var onlyIteration = await this.ResolveIterationIdAsync(liveRequest, ct);
                var onlyThreadPass = await this.EvaluateThreadPassAsync(liveRequest, onlyIteration, onlyStatuses, ct);
                return CompleteOutcome(
                    activity, startedAt, liveRequest,
                    onlyThreadPass.ApplyTo(
                        new PullRequestSynchronizationOutcome(
                            PullRequestSynchronizationReviewDecision.None, PullRequestSynchronizationLifecycleDecision.None, [])));
            }

            if (!request.AllowReviewSubmission)
            {
                outcome = new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.None,
                    PullRequestSynchronizationLifecycleDecision.None,
                    [
                        $"No shared synchronization action was required for active PR #{request.PullRequestId} during {request.SummaryLabel}.",
                    ]);
                return CompleteOutcome(activity, startedAt, request, outcome);
            }

            if (blockedPullRequestStore is not null && await blockedPullRequestStore.IsBlockedAsync(
                    request.ClientId,
                    request.ProviderScopePath,
                    request.ProviderProjectKey,
                    request.RepositoryId,
                    request.PullRequestId,
                    ct))
            {
                logger.LogInformation(
                    "Skipping review synchronization for active PR #{PullRequestId} during {SummaryLabel}: the pull request is blocked from review processing.",
                    request.PullRequestId,
                    request.SummaryLabel);
                outcome = new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.None,
                    PullRequestSynchronizationLifecycleDecision.None,
                    [
                        $"Pull request #{request.PullRequestId} is blocked from review processing; no review job was created during {request.SummaryLabel}.",
                    ]);
                return CompleteOutcome(activity, startedAt, request, outcome);
            }

            var observation = discussions is null ? null : await this.TryObserveDiscussionsAsync(request, ct);
            request = ApplyObservation(request, observation);
            if (request.PullRequestStatus != PrStatus.Active)
            {
                return CompleteOutcome(activity, startedAt, request, await this.SynchronizeLifecycleAsync(request, ct, observation));
            }

            var suppression = await this.EvaluateSuppressionAsync(request, ct);
            if (suppression is not null)
            {
                return CompleteOutcome(activity, startedAt, request, suppression);
            }

            var ownership = new ThreadOwnershipSnapshot(this, request);
            var threadStatuses = new ReviewerThreadStatusSnapshot(request, ownership, observation);
            if (discussions is null)
            {
                await this.RunThreadMemoryStateMachineAsync(request, threadStatuses, ct);
                await this.IngestRetainedThreadsAsync(request, ownership, ct);
            }

            var iterationId = await this.ResolveIterationIdAsync(request, ct);
            activity?.SetTag("pull_request.iteration_id", iterationId);

            // The conversation is decided here, above every review-intake return below, because none of them
            // speak for it: a declined increment, a reconciled duplicate and every change-detection branch
            // are all answers about the files.
            var threadPass = await this.EvaluateThreadPassAsync(request, iterationId, threadStatuses, ct);
            activity?.SetTag("pull_request.thread_pass_decision", threadPass.Decision.ToString().ToLowerInvariant());

            return await this.CompleteReviewIntakeAsync(request, iterationId, threadStatuses, threadPass, activity, startedAt, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("pull_request.error_type", ex.GetType().FullName ?? ex.GetType().Name);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<PreparedPullRequestSynchronization> PrepareAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct = default)
    {
        var startedAt = Stopwatch.StartNew();
        using var preparation = CrawlingActivitySource.StartActivity("pull_request.synchronize.prepare");
        preparation?.SetTag(ActivationSourceTagName, request.ActivationSource.ToString().ToLowerInvariant());
        preparation?.SetTag("pull_request.id", request.PullRequestId);

        if (request.PullRequestStatus != PrStatus.Active || !request.AllowReviewSubmission)
        {
            // Lifecycle processing does not admit new file reviews and remains outside the admission lease.
            var outcome = await this.SynchronizeAsync(request, ct);
            return new PreparedPullRequestSynchronization(request, (_, _) => Task.FromResult(outcome));
        }

        if (blockedPullRequestStore is not null && await blockedPullRequestStore.IsBlockedAsync(
                request.ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId, ct))
        {
            var outcome = new PullRequestSynchronizationOutcome(
                PullRequestSynchronizationReviewDecision.None,
                PullRequestSynchronizationLifecycleDecision.None,
                [$"Pull request #{request.PullRequestId} is blocked from review processing; no review job was created during {request.SummaryLabel}."]);
            return new PreparedPullRequestSynchronization(request, (_, _) => Task.FromResult(outcome));
        }

        var observation = discussions is null ? null : await this.TryObserveDiscussionsAsync(request, ct);
        request = ApplyObservation(request, observation);
        if (request.PullRequestStatus != PrStatus.Active)
        {
            var lifecycle = await this.SynchronizeLifecycleAsync(request, ct, observation);
            return new PreparedPullRequestSynchronization(request, (_, _) => Task.FromResult(lifecycle));
        }

        var suppressed = await this.EvaluateSuppressionAsync(request, ct);
        if (suppressed is not null)
        {
            return new PreparedPullRequestSynchronization(request, (_, _) => Task.FromResult(suppressed));
        }

        var ownership = new ThreadOwnershipSnapshot(this, request);
        var threadStatuses = new ReviewerThreadStatusSnapshot(request, ownership, observation);
        if (discussions is null)
        {
            await this.RunThreadMemoryStateMachineAsync(request, threadStatuses, ct);
            await this.IngestRetainedThreadsAsync(request, ownership, ct);
        }

        var iterationId = await this.ResolveIterationIdAsync(request, ct);
        var threadPass = await this.EvaluateThreadPassAsync(request, iterationId, threadStatuses, ct);

        // Change detection can be the first consumer of statuses, or retry a failed maintenance read.
        // Prepare that read before admission, then prevent further provider calls during queue mutation.
        if (threadStatusFetcher is not null && !threadStatuses.HasObservation &&
            await this.GetEngagedRevisionForSkippedIncrementAsync(request, iterationId, ct) is null)
        {
            await this.EvaluateReviewDecisionAsync(request, iterationId, threadStatuses, ct);
        }

        threadStatuses.Freeze();

        return new PreparedPullRequestSynchronization(
            request, async (authorized, completionToken) =>
            {
                using var activity = CrawlingActivitySource.StartActivity("pull_request.synchronize");
                activity?.SetTag(ActivationSourceTagName, request.ActivationSource.ToString().ToLowerInvariant());
                activity?.SetTag("pull_request.provider", request.Provider.ToString().ToLowerInvariant());
                activity?.SetTag("pull_request.status", request.PullRequestStatus.ToString().ToLowerInvariant());
                activity?.SetTag("pull_request.id", request.PullRequestId);
                activity?.SetTag("pull_request.repository_id", request.RepositoryId);
                activity?.SetTag("pull_request.allow_review_submission", request.AllowReviewSubmission);
                activity?.SetTag("pull_request.iteration_id", iterationId);
                activity?.SetTag("pull_request.thread_pass_decision", threadPass.Decision.ToString().ToLowerInvariant());
                try
                {
                    return await this.CompleteReviewIntakeAsync(authorized, iterationId, threadStatuses, threadPass, activity, startedAt, completionToken);
                }
                catch (Exception ex) when (!completionToken.IsCancellationRequested)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    activity?.SetTag("pull_request.error_type", ex.GetType().FullName ?? ex.GetType().Name);
                    throw;
                }
            });
    }

    /// <summary>
    ///     Returns the outcome of an automatic pass over a pull request whose review a user stopped at the head commit
    ///     the pass would review, or <see langword="null" /> when the pass may continue.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Only the crawl and the webhooks are held back; a review someone asks for ends the suppression in its own
    ///         handler. A new head commit ends the suppression here, and the pass continues as if no review had been
    ///         stopped. A pass that cannot tell the head commit keeps the suppression, because it cannot see that the pull
    ///         request changed. A suppression recorded without a head commit takes the head of the first pass that knows
    ///         one, so the next push ends it. Both writes apply only while the stored suppression is still the one that
    ///         the pass read, with the same head and the same time, so a user who stops the pull request again in the
    ///         meantime keeps the later suppression.
    ///     </para>
    ///     <para>
    ///         A failure to read the suppression lets the pass continue. The suppression saves review cost; it must not
    ///         stop the reviews of every other pull request when the database cannot answer.
    ///     </para>
    /// </remarks>
    private async Task<PullRequestSynchronizationOutcome?> EvaluateSuppressionAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        if (reviewSuppressionStore is null ||
            request.ActivationSource is not (PullRequestActivationSource.Crawl or PullRequestActivationSource.Webhook))
        {
            return null;
        }

        var key = new PullRequestReviewSuppressionKey(
            request.ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId);
        try
        {
            var suppression = await reviewSuppressionStore.GetAsync(key, ct);
            if (suppression is null)
            {
                return null;
            }

            var head = request.ReviewRevision?.HeadSha;
            if (!SuppressesHead(suppression, head))
            {
                await reviewSuppressionStore.ClearIfUnchangedAsync(suppression, ct);
                logger.LogInformation(
                    "Automatic reviews of PR #{PullRequestId} resume during {SummaryLabel}: the head moved from {StoppedHead} to {Head} since a user stopped its review.",
                    request.PullRequestId, request.SummaryLabel, suppression.HeadSha, head);
                return null;
            }

            if (head is not null && suppression.HeadSha is null)
            {
                await reviewSuppressionStore.RecordHeadAsync(suppression, head, ct);
            }

            logger.LogInformation(
                "Skipping automatic review of PR #{PullRequestId} during {SummaryLabel}: a user stopped its review and the head has not changed.",
                request.PullRequestId, request.SummaryLabel);
            return SuppressedOutcome(request);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Shared synchronization could not read whether automatic reviews of PR {PullRequestId} are paused; the pass continues.",
                request.PullRequestId);
            return null;
        }
    }

    /// <summary>
    ///     Reads the suppression once more right before an automatic pass queues its review job, and returns the outcome
    ///     of a suppressed pass when a user stopped the pull request at the head the job would review since the first
    ///     read.
    /// </summary>
    /// <remarks>
    ///     A stop writes the suppression and then reads the active jobs of the pull request once more. A pass that read
    ///     no suppression earlier either queues its job before that second read, and the stop finds and stops the job, or
    ///     it reads the suppression here and queues nothing. The read changes nothing: the first evaluation of the pass
    ///     already ended a suppression of another head or recorded a missing head. A failure to read lets the pass
    ///     continue, for the reason given on <see cref="EvaluateSuppressionAsync" />.
    /// </remarks>
    private async Task<PullRequestSynchronizationOutcome?> RecheckSuppressionBeforeQueueingAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        if (reviewSuppressionStore is null ||
            request.ActivationSource is not (PullRequestActivationSource.Crawl or PullRequestActivationSource.Webhook))
        {
            return null;
        }

        try
        {
            var suppression = await reviewSuppressionStore.GetAsync(
                new PullRequestReviewSuppressionKey(
                    request.ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId),
                ct);
            if (suppression is null || !SuppressesHead(suppression, request.ReviewRevision?.HeadSha))
            {
                return null;
            }

            logger.LogInformation(
                "Skipping automatic review of PR #{PullRequestId} during {SummaryLabel}: a user stopped its review while the pass prepared it.",
                request.PullRequestId, request.SummaryLabel);
            return SuppressedOutcome(request);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Shared synchronization could not read again whether automatic reviews of PR {PullRequestId} are paused; the pass continues.",
                request.PullRequestId);
            return null;
        }
    }

    // A suppression holds while the pass sees the head that the stop recorded, or while one of the two heads is unknown.
    private static bool SuppressesHead(PullRequestReviewSuppression suppression, string? head) =>
        head is null || suppression.HeadSha is null || string.Equals(head, suppression.HeadSha, StringComparison.OrdinalIgnoreCase);

    private static PullRequestSynchronizationOutcome SuppressedOutcome(PullRequestSynchronizationRequest request) =>
        new(
            PullRequestSynchronizationReviewDecision.AutomaticReviewsSuppressed,
            PullRequestSynchronizationLifecycleDecision.None,
            [
                $"Automatic reviews of PR #{request.PullRequestId} are paused until the next push because a user stopped its review; no review job was created during {request.SummaryLabel}.",
            ]);

    private static PullRequestSynchronizationRequest ApplyObservation(PullRequestSynchronizationRequest request, PullRequestThreadSnapshot? observation) =>
        observation is null
            ? request
            : request with
            {
                ReviewRevision = observation.ObservedReviewRevision ?? request.ReviewRevision,
                PullRequestStatus = observation.ObservedPullRequestStatus ?? request.PullRequestStatus,
                CandidateIterationId = observation.ObservedReviewRevision is null
                    ? request.CandidateIterationId
                    : ReviewRevisionObservationSequence.FromRevision(observation.ObservedReviewRevision),
            };

    private async Task<PullRequestThreadSnapshot> TryObserveDiscussionsAsync(PullRequestSynchronizationRequest request, CancellationToken ct)
    {
        try
        {
            return await discussions!.ObserveAsync(
                request with
                {
                    DeferMemoryProcessing = request.AllowReviewSubmission && !request.DiscussionOnly && request.PullRequestStatus == PrStatus.Active,
                }, ct);
        }
        catch (DiscussionObservationUnavailableException exception) when (!ct.IsCancellationRequested)
        {
            return new PullRequestThreadSnapshot(DateTimeOffset.UtcNow, [], [], false)
            {
                ReadFailure = exception, ObservedPullRequestStatus = exception.PullRequestStatus, ObservedReviewRevision = exception.ReviewRevision,
            };
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                "Discussion observation failed for PR {PullRequestId}; file review intake continues. {ExceptionType}, code {ErrorCode}.", request.PullRequestId,
                exception.GetType().Name, exception.HResult);
            return new PullRequestThreadSnapshot(DateTimeOffset.UtcNow, [], [], false) { ReadFailure = exception };
        }
    }

    private async Task<PullRequestSynchronizationOutcome> CompleteReviewIntakeAsync(
        PullRequestSynchronizationRequest request,
        int iterationId,
        ReviewerThreadStatusSnapshot threadStatuses,
        ThreadPassTriggerResult threadPass,
        Activity? activity,
        Stopwatch startedAt,
        CancellationToken ct)
    {
        var subsequentIncrementSkip = await this.EvaluateSubsequentIncrementAsync(request, iterationId, ct);
        if (subsequentIncrementSkip is not null)
        {
            return CompleteOutcome(activity, startedAt, request, threadPass.ApplyTo(subsequentIncrementSkip));
        }

        var currentRevisionKey = ReviewRevisionKeys.TryGetStoredKey(request.ReviewRevision);
        var activeJobReconciliation = await this.ReconcileActiveJobsAsync(request, currentRevisionKey, ct);
        if (activeJobReconciliation.DuplicateOutcome is not null)
        {
            return CompleteOutcome(
                activity,
                startedAt,
                request,
                threadPass.ApplyTo(activeJobReconciliation.DuplicateOutcome));
        }

        var reviewDecision = await this.EvaluateReviewDecisionAsync(
            request,
            iterationId,
            threadStatuses,
            ct);
        if (reviewDecision is not null)
        {
            return CompleteOutcome(
                activity,
                startedAt,
                request,
                threadPass.ApplyTo(MergeOutcome(activeJobReconciliation, reviewDecision)));
        }

        var outcome = await this.SubmitReviewJobAsync(
            request,
            iterationId,
            currentRevisionKey,
            activeJobReconciliation,
            activity,
            ct);
        return CompleteOutcome(activity, startedAt, request, threadPass.ApplyTo(outcome));
    }

    /// <summary>
    ///     Decides whether the reviewer's threads on this pull request are due a visit, and queues the pass
    ///     that pays it.
    /// </summary>
    /// <remarks>
    ///     Two gates and two conditions, and nothing else. The gates are the client's comment-resolution
    ///     setting and the provider's advertised ability to write a thread status; neither the first-increment
    ///     guard nor the file pass's decision nor the existence of a review job has any say. A pass is due when
    ///     the pull request's revision differs from the revision the threads were last checked at, or when a
    ///     reviewer-owned thread has gained a non-reviewer comment since its stored count. The predicate is the
    ///     same on crawl, webhook and manual activation.
    /// </remarks>
    private async Task<ThreadPassTriggerResult> EvaluateThreadPassAsync(
        PullRequestSynchronizationRequest request,
        int iterationId,
        ReviewerThreadStatusSnapshot threadStatuses,
        CancellationToken ct)
    {
        if (threadPassJobs is null || clientRegistry is null || providerRegistry is null
            || threadStatusFetcher is null || prScanRepository is null)
        {
            return ThreadPassTriggerResult.None;
        }

        try
        {
            var behavior = await clientRegistry.GetCommentResolutionBehaviorAsync(request.ClientId, ct);
            if (behavior == CommentResolutionBehavior.Disabled)
            {
                return ThreadPassTriggerResult.ResolutionDisabled;
            }

            var capabilities = providerRegistry.GetRegisteredCapabilities(request.Provider);
            if (!ReviewThreadCapabilities.Advertises(capabilities, ReviewThreadCapabilities.Status))
            {
                return ThreadPassTriggerResult.ProviderUnsupported;
            }

            var scan = await this.TryGetScanAsync(request, ct);
            var currentThreads = await threadStatuses.GetAsync(threadStatusFetcher, ct);
            var revisionKey = ReviewRevisionKeys.GetStoredKey(request.ReviewRevision, iterationId);

            var revisionMoved = !string.Equals(
                scan?.LastThreadPassRevisionKey,
                revisionKey,
                StringComparison.Ordinal);
            if (!revisionMoved && !HasNewReviewerThreadReplies(currentThreads, scan))
            {
                return ThreadPassTriggerResult.NotDue;
            }

            var observedReplyCounts = currentThreads
                .Where(thread => !string.IsNullOrWhiteSpace(thread.ThreadId))
                .ToDictionary(
                    thread => thread.ThreadId!,
                    thread => thread.NonReviewerReplyCount,
                    StringComparer.Ordinal);

            var job = new ThreadPassJob(
                providerRegistry.CompatibilityCodec.PrepareSynchronizationJobSource(
                    request.CodeReview, request.ProviderScopePath, request.ProviderProjectKey, request.PullRequestId),
                Guid.NewGuid(),
                request.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                iterationId,
                revisionKey,
                ThreadPassTriggerKey.Build(revisionKey, observedReplyCounts));

            if (request.CodeReview is not null)
            {
                job.SetProviderReviewContext(request.CodeReview);
            }

            var claim = await threadPassJobs.TryClaimAsync(job, ct);
            if (!claim.WasClaimed)
            {
                return new ThreadPassTriggerResult(
                    PullRequestSynchronizationThreadPassDecision.AlreadyClaimed,
                    claim.BlockingJob?.Id,
                    $"A thread pass for PR #{request.PullRequestId} is already accounted for; no second one was queued during {request.SummaryLabel}.");
            }

            return new ThreadPassTriggerResult(
                PullRequestSynchronizationThreadPassDecision.Queued,
                job.Id,
                $"Queued a thread pass for PR #{request.PullRequestId} at revision {revisionKey} via {request.SummaryLabel}.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The conversation failing to be scheduled must never stop the files being reviewed. It must
            // equally never read as "nothing was due": a caller told None cannot tell a pull request whose
            // threads were up to date from one whose threads nobody managed to look at.
            logger.LogWarning(
                ex,
                "Shared synchronization failed to evaluate the thread pass for PR {PullRequestId}.",
                request.PullRequestId);
            return new ThreadPassTriggerResult(
                PullRequestSynchronizationThreadPassDecision.Failed,
                null,
                $"Could not decide whether PR #{request.PullRequestId} was due a thread pass during {request.SummaryLabel}: {ex.Message}");
        }
    }

    private async Task<int> ResolveIterationIdAsync(PullRequestSynchronizationRequest request, CancellationToken ct)
    {
        var iterationId = request.CandidateIterationId ?? ReviewRevisionObservationSequence.FromRevision(request.ReviewRevision);
        if (iterationId.HasValue)
        {
            return iterationId.Value;
        }

        if (iterationResolver is null)
        {
            throw new InvalidOperationException("No pull-request iteration resolver is registered for shared synchronization.");
        }

        return await iterationResolver.GetLatestIterationIdAsync(
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            ct);
    }

    private async Task<PullRequestSynchronizationOutcome> SubmitReviewJobAsync(
        PullRequestSynchronizationRequest request,
        int iterationId,
        string? currentRevisionKey,
        ActiveJobReconciliationResult activeJobReconciliation,
        Activity? activity,
        CancellationToken ct)
    {
        var job = new ReviewJob(
            providerRegistry.CompatibilityCodec.PrepareSynchronizationJobSource(
                request.CodeReview, request.ProviderScopePath, request.ProviderProjectKey, request.PullRequestId),
            Guid.NewGuid(),
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            iterationId);

        job.SetReviewPipelineProfile(await this.ResolveReviewPipelineProfileIdAsync(request, ct));
        if (clientRegistry is not null)
        {
            job.SetFileReviewGrouping(await clientRegistry.GetFileReviewGroupingSettingsAsync(request.ClientId, ct));
        }

        // The same "nothing has changed here" rule runs again when the job executes, where it deletes the
        // job rather than recording a skip. Clearing only the intake copy would leave an explicit request
        // accepted, acknowledged with a job id, and then silently dropped, so the intent travels with the job.
        job.SetAllowUnchangedResubmission(request.AllowUnchangedResubmission);

        if (request.ReviewTemperature.HasValue)
        {
            job.SetAiConfig(job.AiConnectionId, job.AiModel, request.ReviewTemperature);
        }

        if (request.CodeReview is not null)
        {
            job.SetProviderReviewContext(request.CodeReview);
        }

        if (request.ReviewRevision is not null)
        {
            job.SetReviewRevision(request.ReviewRevision);
        }

        var scopeOutcome = this.TryApplyProCursorSourceScope(request, job);
        if (scopeOutcome is not null)
        {
            return MergeOutcome(activeJobReconciliation, scopeOutcome);
        }

        var suppressed = await this.RecheckSuppressionBeforeQueueingAsync(request, ct);
        if (suppressed is not null)
        {
            return MergeOutcome(activeJobReconciliation, suppressed);
        }

        var addResult = await jobs.TryAddIfNoActiveDuplicateAsync(job, ct);
        if (!addResult.WasAdded)
        {
            var duplicateRevisionKey = ReviewRevisionKeys.TryGetStoredKey(job.ReviewRevisionReference);
            var duplicateActionSummary = !string.IsNullOrWhiteSpace(duplicateRevisionKey)
                ? $"Skipped duplicate active job for PR #{request.PullRequestId} at revision {duplicateRevisionKey} via {request.SummaryLabel}."
                : $"Skipped duplicate active job for PR #{request.PullRequestId} at iteration {iterationId} via {request.SummaryLabel}.";

            return new PullRequestSynchronizationOutcome(
                PullRequestSynchronizationReviewDecision.DuplicateActiveJob,
                activeJobReconciliation.LifecycleDecision,
                [
                    .. activeJobReconciliation.ActionSummaries,
                    duplicateActionSummary,
                ],
                addResult.DuplicateJob?.Id);
        }

        if (addResult.CancelledSupersededJobCount > 0
            && !activeJobReconciliation.ActionSummaries.Any(summary => summary.Contains(
                "Cancelled ",
                StringComparison.OrdinalIgnoreCase)))
        {
            activeJobReconciliation = new ActiveJobReconciliationResult(
                activeJobReconciliation.DuplicateOutcome,
                PullRequestSynchronizationLifecycleDecision.CancelledActiveJobs,
                [
                    .. activeJobReconciliation.ActionSummaries,
                    $"Cancelled {addResult.CancelledSupersededJobCount} superseded active review job(s) for PR #{request.PullRequestId} before evaluating revision {currentRevisionKey} via {request.SummaryLabel}.",
                ]);
        }

        activity?.SetTag("pull_request.job_id", job.Id);

        if (request.PrTitle is not null || request.RepositoryName is not null || request.SourceBranch is not null ||
            request.TargetBranch is not null)
        {
            job.SetPrContext(request.PrTitle, request.RepositoryName, request.SourceBranch, request.TargetBranch);
            await jobs.UpdatePrContextAsync(
                job.Id,
                request.PrTitle,
                request.RepositoryName,
                request.SourceBranch,
                request.TargetBranch,
                ct);
        }

        return new PullRequestSynchronizationOutcome(
            PullRequestSynchronizationReviewDecision.Submitted,
            activeJobReconciliation.LifecycleDecision,
            [
                .. activeJobReconciliation.ActionSummaries,
                $"Submitted review intake job for PR #{request.PullRequestId} at iteration {iterationId} via {request.SummaryLabel}.",
            ],
            job.Id);
    }

    private static PullRequestSynchronizationOutcome CompleteOutcome(
        Activity? activity,
        Stopwatch stopwatch,
        PullRequestSynchronizationRequest request,
        PullRequestSynchronizationOutcome outcome)
    {
        stopwatch.Stop();

        var activationSource = request.ActivationSource.ToString().ToLowerInvariant();
        var reviewDecision = outcome.ReviewDecision.ToString().ToLowerInvariant();
        var lifecycleDecision = outcome.LifecycleDecision.ToString().ToLowerInvariant();
        var pullRequestStatus = request.PullRequestStatus.ToString().ToLowerInvariant();

        activity?.SetTag("pull_request.review_decision", reviewDecision);
        activity?.SetTag("pull_request.lifecycle_decision", lifecycleDecision);
        activity?.SetTag("pull_request.action_summary_count", outcome.ActionSummaries.Count);
        activity?.SetStatus(ActivityStatusCode.Ok);

        var tags = new TagList
        {
            { ActivationSourceTagName, activationSource },
            { "pull_request.status", pullRequestStatus },
            { "pull_request.review_decision", reviewDecision },
            { "pull_request.lifecycle_decision", lifecycleDecision },
        };

        PullRequestSynchronizationCounter.Add(1, tags);
        PullRequestSynchronizationDuration.Record(stopwatch.Elapsed.TotalSeconds, tags);
        return outcome;
    }

    private async Task<PullRequestSynchronizationOutcome> SynchronizeLifecycleAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct, PullRequestThreadSnapshot? authoritativeObservation = null)
    {
        // The pull request has stopped being active: merged, abandoned, or closed. This is the moment the
        // correctness measurement is taken, and it runs before the job reconciliation below because the common
        // case has no active job left to cancel: the review finished long before the pull request did. The
        // sealer decides for itself whether anything is measurable, and never throws back into the crawl.
        //
        // The threads are observed once first. A human thread that reached its resolved state as part of this
        // close has never been seen in that state: every earlier pass ran while the pull request was active,
        // and there will be no later one. Its harvested judgement was taken while the thread was still open,
        // before the acted-on question could have an answer, and the seal counts only judgements already
        // recorded.
        var finalObservationRetained = discussions is null;
        if (discussions is not null)
        {
            try
            {
                authoritativeObservation ??= await discussions.ObserveAsync(request, ct);
            }
            catch (DiscussionObservationUnavailableException exception) when (!ct.IsCancellationRequested)
            {
                authoritativeObservation = new PullRequestThreadSnapshot(DateTimeOffset.UtcNow, [], [], false)
                {
                    ReadFailure = exception, ObservedPullRequestStatus = exception.PullRequestStatus, ObservedReviewRevision = exception.ReviewRevision,
                };
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Final discussion synchronization failed for PR {PullRequestId}: {ExceptionType}, code {ErrorCode}.", request.PullRequestId,
                    exception.GetType().Name, exception.HResult);
            }

            if (authoritativeObservation?.ObservedPullRequestStatus is not (PrStatus.Completed or PrStatus.Abandoned))
            {
                return new(
                    PullRequestSynchronizationReviewDecision.None, PullRequestSynchronizationLifecycleDecision.None,
                    ["Pull-request closure is unconfirmed; lifecycle work remains pending."]);
            }

            request = request with { PullRequestStatus = authoritativeObservation.ObservedPullRequestStatus.Value };
            finalObservationRetained = authoritativeObservation.CurrentConsumersRetained;
        }

        if (finalObservationRetained && await this.ObserveThreadsOnCloseAsync(request, ct))
        {
            await this.SealCodeInsightMetricAsync(request, ct);
        }

        var activeJobs = await jobs.GetActiveJobsForConfigAsync(
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            ct);
        if (request.DiscussionOnly)
        {
            var equivalent = await jobs.FindActiveByProviderCoordinatesAsync(
                request.ClientId, request.Provider, request.ProviderScopePath,
                request.ProviderProjectKey, request.RepositoryId, request.PullRequestId, ct);
            activeJobs = activeJobs.Concat(equivalent).DistinctBy(job => job.Id).ToList();
        }

        var matchingJobs = activeJobs
            .Where(job => IsSamePullRequestTarget(job, request)
                          && job.PullRequestId == request.PullRequestId)
            .ToList();

        foreach (var job in matchingJobs)
        {
            await jobs.SetCancelledAsync(job.Id, ct);
        }

        // A closed pull request terminates every unit of work over it, not only the review jobs this method
        // can see through the job repository. The thread pass is its own entity with its own repository, so it
        // is cancelled here, in the same pass, before the outcome is returned.
        var cancelledThreadPasses = await this.CancelActiveThreadPassesAsync(request, ct);
        await this.RemoveSuppressionOfClosedPullRequestAsync(request, ct);

        var pullRequestStatus = request.PullRequestStatus.ToString().ToLowerInvariant();
        var actionSummaries = new List<string>(2);

        if (matchingJobs.Count > 0)
        {
            actionSummaries.Add(
                $"Cancelled {matchingJobs.Count} active review job(s) for PR #{request.PullRequestId} because the pull request is {pullRequestStatus}.");
        }

        if (cancelledThreadPasses > 0)
        {
            actionSummaries.Add(
                $"Cancelled {cancelledThreadPasses} active thread pass(es) for PR #{request.PullRequestId} because the pull request is {pullRequestStatus}.");
        }

        if (actionSummaries.Count == 0)
        {
            return new PullRequestSynchronizationOutcome(
                PullRequestSynchronizationReviewDecision.None,
                PullRequestSynchronizationLifecycleDecision.NoActiveJobsToCancel,
                [
                    $"No active review jobs required cancellation for PR #{request.PullRequestId} because the pull request is {pullRequestStatus}.",
                ]);
        }

        return new PullRequestSynchronizationOutcome(
            PullRequestSynchronizationReviewDecision.None,
            PullRequestSynchronizationLifecycleDecision.CancelledActiveJobs,
            actionSummaries);
    }

    /// <summary>
    ///     Removes the pause of automatic reviews that a stop recorded for a pull request that is now merged or closed.
    ///     No automatic pass reviews such a pull request again, so the pause has no effect left.
    /// </summary>
    /// <remarks>
    ///     A failure is logged and the lifecycle pass continues. The next refresh of the pull request list removes the
    ///     pause of a pull request that it reads as merged or closed.
    /// </remarks>
    private async Task RemoveSuppressionOfClosedPullRequestAsync(PullRequestSynchronizationRequest request, CancellationToken ct)
    {
        if (reviewSuppressionStore is null)
        {
            return;
        }

        try
        {
            await reviewSuppressionStore.ClearAsync(
                new PullRequestReviewSuppressionKey(
                    request.ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId),
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Shared synchronization could not remove the pause of automatic reviews of closed PR {PullRequestId}.",
                request.PullRequestId);
        }
    }

    private async Task<int> CancelActiveThreadPassesAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        if (threadPassJobs is null)
        {
            return 0;
        }

        try
        {
            if (request.DiscussionOnly && request.Provider == ScmProvider.AzureDevOps)
            {
                return await threadPassJobs.CancelActiveByProviderCoordinatesAsync(
                    request.ClientId, request.Provider,
                    request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId, ct);
            }

            return await threadPassJobs.CancelActiveForPullRequestAsync(
                request.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Cancelling thread-pass work for closed PR {PullRequestId} failed.",
                request.PullRequestId);
            if (request.DiscussionOnly)
            {
                throw;
            }

            return 0;
        }
    }

    /// <summary>Requires retained close evidence before sealing, while allowing lifecycle cancellation to proceed on failure.</summary>
    private async Task<bool> ObserveThreadsOnCloseAsync(PullRequestSynchronizationRequest request, CancellationToken ct)
    {
        if (codeInsightCloseObserver is null)
        {
            return true;
        }

        try
        {
            var key = new CodeInsightPullRequestKey(request.ClientId, request.RepositoryId, request.PullRequestId);
            if (codeInsightCloseObserver is ICodeInsightAcknowledgedCloseObserver acknowledged)
            {
                return (await acknowledged.ObserveAcknowledgedAsync(key, request.ProviderScopePath, request.ProviderProjectKey, ct)).Retained;
            }

            await codeInsightCloseObserver.ObserveAsync(key, request.ProviderScopePath, request.ProviderProjectKey, ct);
            return true;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                "Close discussion observation failed for PR {PullRequestId}: {ExceptionType}, code {ErrorCode}.",
                request.PullRequestId, exception.GetType().Name, exception.HResult);
            return false;
        }
    }

    /// <summary>
    ///     Seals the pull request's code-insight measurement, once, at its first observed close. Every close
    ///     type seals identically: a finding the reviewer got right was right whether or not the pull request
    ///     was merged.
    /// </summary>
    private async Task SealCodeInsightMetricAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        if (codeInsightMetricSealer is null)
        {
            return;
        }

        try
        {
            await codeInsightMetricSealer.SealAsync(
                new CodeInsightPullRequestKey(request.ClientId, request.RepositoryId, request.PullRequestId),
                request.PullRequestStatus.ToString(),
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The sealer already swallows its own failures; this is the belt to that braces, because lifecycle
            // synchronization has to cancel superseded jobs whatever a measurement does.
            logger.LogWarning(
                ex,
                "Sealing the code-insight measurement for PR {PullRequestId} failed; lifecycle synchronization continues.",
                request.PullRequestId);
        }
    }

    private async Task<PullRequestSynchronizationOutcome?> EvaluateReviewDecisionAsync(
        PullRequestSynchronizationRequest request,
        int iterationId,
        ReviewerThreadStatusSnapshot threadStatuses,
        CancellationToken ct)
    {
        var existingJob = jobs.FindActiveJob(
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            iterationId);

        if (existingJob is not null)
        {
            return new PullRequestSynchronizationOutcome(
                PullRequestSynchronizationReviewDecision.DuplicateActiveJob,
                PullRequestSynchronizationLifecycleDecision.None,
                [
                    $"Skipped duplicate active job for PR #{request.PullRequestId} at iteration {iterationId} via {request.SummaryLabel}.",
                ],
                existingJob.Id);
        }

        // Everything below this point is change detection: heuristics that keep the automatic loop from
        // reviewing the same revision over and over. A caller that asked for this review explicitly has
        // already decided it wants the work done, so the heuristics do not apply to it. Duplicate detection
        // stays above, because two concurrent reviews of one revision are a defect under any trigger.
        if (request.AllowUnchangedResubmission)
        {
            return null;
        }

        var completedSameIterationAlreadyReviewed = jobs.FindCompletedJob(
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            iterationId) is not null;

        // A prior review for this exact revision already failed and was never completed. Suppress ALL automatic
        // re-review (including same-revision thread replies) so a deterministic failure cannot loop and burn cost.
        // Only genuinely new commits (a new iteration) or a manual restart will queue another review.
        if (!completedSameIterationAlreadyReviewed
            && jobs.FindFailedJob(
                request.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                iterationId) is not null)
        {
            logger.LogInformation(
                "Skipping automatic re-review of PR {PullRequestId} at iteration {IterationId}: a prior review failed at this revision and the pull request has not been updated. A manual restart is required.",
                request.PullRequestId,
                iterationId);
            return CreateFailedAwaitingRestartOutcome(request, iterationId);
        }

        if (!completedSameIterationAlreadyReviewed
            && await this.WasAdmissionRefusedAtThisRevisionAsync(request, iterationId, ct))
        {
            return CreateAdmissionRefusedOutcome(request, iterationId);
        }

        if (prScanRepository is null || threadStatusFetcher is null)
        {
            return completedSameIterationAlreadyReviewed
                ? CreateNoReviewChangesOutcome(request, iterationId)
                : null;
        }

        try
        {
            var scan = await prScanRepository.GetAsync(
                request.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                ct);
            if (scan is null)
            {
                return completedSameIterationAlreadyReviewed
                    ? CreateNoReviewChangesOutcome(request, iterationId)
                    : null;
            }

            var iterationKey = ReviewRevisionKeys.GetStoredKey(request.ReviewRevision, iterationId);
            if (!string.Equals(scan.LastProcessedCommitId, iterationKey, StringComparison.Ordinal))
            {
                return completedSameIterationAlreadyReviewed
                    ? CreateNoReviewChangesOutcome(request, iterationId)
                    : null;
            }

            if (threadStatuses.IsUnobservedAfterPreparation)
            {
                return new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.None,
                    PullRequestSynchronizationLifecycleDecision.None,
                    [
                        $"Deferred review intake for PR #{request.PullRequestId} during {request.SummaryLabel}: reviewer thread statuses must be observed in another synchronization pass.",
                    ]);
            }

            var currentThreads = await threadStatuses.GetAsync(threadStatusFetcher, ct);

            return HasNewReviewerThreadReplies(currentThreads, scan)
                ? null
                : CreateNoReviewChangesOutcome(request, iterationId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Shared synchronization failed to evaluate review changes for PR {PullRequestId}; defaulting to queue review work.",
                request.PullRequestId);
            return null;
        }
    }

    /// <summary>
    ///     Returns a skipped-increment outcome when automatic processing is configured for the first revision only,
    ///     or <see langword="null" /> when review intake may proceed.
    /// </summary>
    /// <remarks>
    ///     The guard precedes active-job reconciliation so an accepted job is not superseded when its replacement
    ///     would be refused.
    /// </remarks>
    private async Task<PullRequestSynchronizationOutcome?> EvaluateSubsequentIncrementAsync(
        PullRequestSynchronizationRequest request,
        int iterationId,
        CancellationToken ct)
    {
        var engagedRevisionKey = await this.GetEngagedRevisionForSkippedIncrementAsync(request, iterationId, ct);
        if (engagedRevisionKey is null)
        {
            return null;
        }

        var revisionKey = ReviewRevisionKeys.GetStoredKey(request.ReviewRevision, iterationId);
        logger.LogInformation(
            "Skipping review intake for PR {PullRequestId} at revision {RevisionKey} during {SummaryLabel}: this client already has a review at revision {EngagedRevisionKey} and reviews only the first increment.",
            request.PullRequestId, revisionKey, request.SummaryLabel, engagedRevisionKey);
        await this.RecordPendingReviewAsync(request, revisionKey, ct);
        return CreateSubsequentIncrementSkippedOutcome(request, revisionKey, engagedRevisionKey);
    }

    private async Task<string?> GetEngagedRevisionForSkippedIncrementAsync(
        PullRequestSynchronizationRequest request,
        int iterationId,
        CancellationToken ct)
    {
        // Manual activation and unchanged resubmission bypass the automatic increment guard.
        if (request.ActivationSource is not (PullRequestActivationSource.Crawl or PullRequestActivationSource.Webhook)
            || request.AllowUnchangedResubmission)
        {
            return null;
        }

        // Without a client registry, automatic increment gating is disabled.
        if (clientRegistry is null)
        {
            return null;
        }

        if (await clientRegistry.GetReviewEveryIncrementEnabledAsync(request.ClientId, ct))
        {
            return null;
        }

        var engagedJobRevision = await jobs.GetLatestEngagedRevisionAsync(
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            ct);

        // A revision already processed by this client is not a new increment.
        var revisionKey = ReviewRevisionKeys.GetStoredKey(request.ReviewRevision, iterationId);
        if (string.Equals(engagedJobRevision?.StoredRevisionKey, revisionKey, StringComparison.Ordinal))
        {
            return null;
        }

        // The scan watermark survives deletion of completed jobs with no findings.
        var scan = await this.TryGetScanAsync(request, ct);
        if (string.Equals(scan?.LastProcessedCommitId, revisionKey, StringComparison.Ordinal))
        {
            return null;
        }

        // An unprocessed scan has no review watermark and must not suppress the first review.
        var engagedRevisionKey = engagedJobRevision?.StoredRevisionKey ?? scan?.LastProcessedCommitId;
        if (string.IsNullOrEmpty(engagedRevisionKey))
        {
            return null;
        }

        return engagedRevisionKey;
    }

    /// <summary>
    ///     Records the revision the guard just declined, so that a person can be shown a pull request has moved
    ///     on and offered the review of it. Nothing else knows: the head revision reaches the product only
    ///     through whoever last spoke to the provider, and the surfaces that would offer the action have not.
    /// </summary>
    /// <remarks>
    ///     Best-effort. A pull request left unreviewed is the decision that was just taken and stands whether or
    ///     not it can be advertised, so a failed write is logged and the decline returned unchanged.
    /// </remarks>
    private async Task RecordPendingReviewAsync(
        PullRequestSynchronizationRequest request,
        string revisionKey,
        CancellationToken ct)
    {
        if (prScanPendingReviewWriter is null)
        {
            return;
        }

        try
        {
            await prScanPendingReviewWriter.SetPendingReviewRevisionAsync(
                request.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                revisionKey,
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Shared synchronization declined to review PR {PullRequestId} at revision {RevisionKey} but could not record it as awaiting a review.",
                request.PullRequestId,
                revisionKey);
        }
    }

    private async Task<ReviewPrScan?> TryGetScanAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        if (prScanRepository is null)
        {
            return null;
        }

        try
        {
            return await prScanRepository.GetAsync(
                request.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                ct) ?? await prScanRepository.FindByProviderCoordinatesAsync(
                request.ClientId, request.Provider,
                request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Shared synchronization failed to read the scan watermark for PR {PullRequestId}.",
                request.PullRequestId);
            return null;
        }
    }

    private async Task<ActiveJobReconciliationResult> ReconcileActiveJobsAsync(
        PullRequestSynchronizationRequest request,
        string? currentRevisionKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currentRevisionKey))
        {
            return ActiveJobReconciliationResult.None;
        }

        var activeJobs = await jobs.GetActiveJobsForConfigAsync(
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            ct);
        var matchingJobs = activeJobs
            .Where(job => IsSamePullRequestTarget(job, request)
                          && job.PullRequestId == request.PullRequestId)
            .ToList();
        if (matchingJobs.Count == 0)
        {
            return ActiveJobReconciliationResult.None;
        }

        var duplicateJob = matchingJobs.FirstOrDefault(job =>
            string.Equals(GetStoredRevisionKey(job), currentRevisionKey, StringComparison.Ordinal));
        var supersededJobs = matchingJobs
            .Where(job => !string.Equals(GetStoredRevisionKey(job), currentRevisionKey, StringComparison.Ordinal))
            .ToList();

        var actionSummaries = new List<string>();
        var lifecycleDecision = PullRequestSynchronizationLifecycleDecision.None;

        if (supersededJobs.Count > 0)
        {
            foreach (var supersededJob in supersededJobs)
            {
                await jobs.SetSupersededAsync(supersededJob.Id, ct);
            }

            lifecycleDecision = PullRequestSynchronizationLifecycleDecision.CancelledActiveJobs;
            actionSummaries.Add(
                $"Cancelled {supersededJobs.Count} superseded active review job(s) for PR #{request.PullRequestId} before evaluating revision {currentRevisionKey} via {request.SummaryLabel}.");
        }

        if (duplicateJob is null)
        {
            return new ActiveJobReconciliationResult(null, lifecycleDecision, actionSummaries);
        }

        actionSummaries.Add($"Skipped duplicate active job for PR #{request.PullRequestId} at revision {currentRevisionKey} via {request.SummaryLabel}.");
        return new ActiveJobReconciliationResult(
            new PullRequestSynchronizationOutcome(
                PullRequestSynchronizationReviewDecision.DuplicateActiveJob,
                lifecycleDecision,
                actionSummaries,
                duplicateJob.Id),
            lifecycleDecision,
            actionSummaries);
    }

    private static PullRequestSynchronizationOutcome MergeOutcome(
        ActiveJobReconciliationResult reconciliation,
        PullRequestSynchronizationOutcome outcome)
    {
        if (reconciliation.ActionSummaries.Count == 0
            && reconciliation.LifecycleDecision == PullRequestSynchronizationLifecycleDecision.None)
        {
            return outcome;
        }

        return new PullRequestSynchronizationOutcome(
            outcome.ReviewDecision,
            reconciliation.LifecycleDecision == PullRequestSynchronizationLifecycleDecision.None
                ? outcome.LifecycleDecision
                : reconciliation.LifecycleDecision,
            [.. reconciliation.ActionSummaries, .. outcome.ActionSummaries],
            outcome.JobId);
    }

    private static string GetStoredRevisionKey(ReviewJob job)
    {
        return ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);
    }

    private static bool IsSamePullRequestTarget(ReviewJob job, PullRequestSynchronizationRequest request)
    {
        if (job.ClientId != request.ClientId)
        {
            return false;
        }

        if (request.DiscussionOnly && request.Provider == ScmProvider.AzureDevOps)
        {
            return job.Provider == request.Provider && job.PullRequestId == request.PullRequestId &&
                   string.Equals(job.OrganizationUrl.TrimEnd('/'), request.ProviderScopePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(job.ProjectId, request.ProviderProjectKey, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(job.RepositoryId, request.RepositoryId, StringComparison.OrdinalIgnoreCase);
        }

        if (request.CodeReview is not null)
        {
            return job.Provider == request.CodeReview.Repository.Host.Provider
                   && string.Equals(job.HostBaseUrl, request.CodeReview.Repository.Host.HostBaseUrl, StringComparison.Ordinal)
                   && string.Equals(job.RepositoryOwnerOrNamespace, request.CodeReview.Repository.OwnerOrNamespace, StringComparison.Ordinal)
                   && string.Equals(job.RepositoryProjectPath, request.CodeReview.Repository.ProjectPath, StringComparison.Ordinal)
                   && job.CodeReviewPlatformKind == request.CodeReview.Platform
                   && string.Equals(job.ExternalCodeReviewId, request.CodeReview.ExternalReviewId, StringComparison.Ordinal)
                   && job.PullRequestId == request.CodeReview.Number;
        }

        return string.Equals(job.RepositoryId, request.RepositoryId, StringComparison.OrdinalIgnoreCase);
    }

    private PullRequestSynchronizationOutcome? TryApplyProCursorSourceScope(
        PullRequestSynchronizationRequest request,
        ReviewJob job)
    {
        if (request.ProCursorSourceScopeMode != ProCursorSourceScopeMode.SelectedSources)
        {
            job.SetProCursorSourceScope(ProCursorSourceScopeMode.AllClientSources, []);
            return null;
        }

        var invalidSourceIds = request.InvalidProCursorSourceIds
                               ?? [];
        var selectedSourceIds = request.ProCursorSourceIds
                                ?? [];

        var invalidSourceIdsList = invalidSourceIds
            .Where(sourceId => sourceId != Guid.Empty)
            .Distinct()
            .ToList();
        if (invalidSourceIdsList.Count > 0)
        {
            return new PullRequestSynchronizationOutcome(
                PullRequestSynchronizationReviewDecision.InvalidSourceScope,
                PullRequestSynchronizationLifecycleDecision.None,
                [
                    $"Skipped review intake for PR #{request.PullRequestId} because the selected ProCursor source scope is invalid.",
                ]);
        }

        var selectedSourceIdsList = selectedSourceIds
            .Where(sourceId => sourceId != Guid.Empty)
            .Distinct()
            .ToList();
        if (selectedSourceIdsList.Count == 0)
        {
            return new PullRequestSynchronizationOutcome(
                PullRequestSynchronizationReviewDecision.EmptySourceScope,
                PullRequestSynchronizationLifecycleDecision.None,
                [
                    $"Skipped review intake for PR #{request.PullRequestId} because the selected ProCursor source scope is empty.",
                ]);
        }

        job.SetProCursorSourceScope(ProCursorSourceScopeMode.SelectedSources, selectedSourceIdsList);
        return null;
    }

    private async Task RunThreadMemoryStateMachineAsync(
        PullRequestSynchronizationRequest request,
        ReviewerThreadStatusSnapshot threadStatuses,
        CancellationToken ct)
    {
        if (threadStatusFetcher is null || threadMemoryService is null || prScanRepository is null)
        {
            return;
        }

        try
        {
            var scan = await prScanRepository.GetAsync(
                request.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                ct);
            if (scan is null)
            {
                return;
            }

            var currentThreads = await threadStatuses.GetAsync(threadStatusFetcher, ct);
            if (currentThreads.Count == 0)
            {
                return;
            }

            var providerScope = request.Host is null
                ? null
                : ProviderSourceIdentity.FromReviewSource(
                    request.Provider,
                    providerRegistry.GetSourceIdentityPolicy(request.Provider).SelectCapturedSource(request.ProviderScopePath, request.Host.HostBaseUrl),
                    providerRegistry.GetSourceIdentityPolicy(request.Provider)).Value;

            foreach (var thread in currentThreads)
            {
                // A provider that groups its threads client-side hands back no identifier, and a transition
                // cannot be attributed to a stored row without one.
                if (string.IsNullOrWhiteSpace(thread.ThreadId))
                {
                    continue;
                }

                var stored = scan.Threads.FirstOrDefault(candidate =>
                    string.Equals(candidate.ThreadId, thread.ThreadId, StringComparison.Ordinal));
                var previousStatus = stored?.LastSeenStatus;
                var currentIntent = providerRegistry.GetCodeReviewPreparationPolicy(request.Provider)
                    .InterpretThreadResolution(thread.Status);
                var isCurrentlyResolved = ThreadResolutionStatusInterpreter.IsResolved(currentIntent);
                var wasPreviouslyResolved =
                    ThreadResolutionStatusInterpreter.IsResolved(providerRegistry.CompatibilityCodec.DecodeStoredThreadResolution(previousStatus));

                if (codeInsightDispositionService is not null)
                {
                    await codeInsightDispositionService.HandleThreadResolvedAsync(
                        new ThreadResolvedDomainEvent(
                            request.ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId,
                            thread.ThreadId, thread.FilePath, null, thread.CommentHistory, threadStatuses.ObservedAt,
                            currentIntent, thread.CodeChangedSinceRaised, thread.Status,
                            providerScope), ct);
                }

                if (isCurrentlyResolved && !wasPreviouslyResolved)
                {
                    var resolved = new ThreadResolvedDomainEvent(
                        request.ClientId,
                        request.ProviderScopePath,
                        request.ProviderProjectKey,
                        request.RepositoryId,
                        request.PullRequestId,
                        thread.ThreadId,
                        thread.FilePath,
                        null,
                        thread.CommentHistory,
                        DateTimeOffset.UtcNow,
                        currentIntent,
                        thread.CodeChangedSinceRaised,
                        thread.Status,
                        providerScope);

                    await threadMemoryService.HandleThreadResolvedAsync(resolved, ct);
                }
                else if (!isCurrentlyResolved && wasPreviouslyResolved)
                {
                    await threadMemoryService.HandleThreadReopenedAsync(
                        new ThreadReopenedDomainEvent(
                            request.ClientId,
                            request.ProviderScopePath,
                            request.ProviderProjectKey,
                            request.RepositoryId,
                            request.PullRequestId,
                            thread.ThreadId,
                            DateTimeOffset.UtcNow),
                        ct);
                }
            }

            await this.UpdateLastSeenStatusesAsync(scan, currentThreads, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Shared synchronization failed while reconciling thread memory for PR {PullRequestId}.",
                request.PullRequestId);
        }
    }

    private async Task IngestRetainedThreadsAsync(
        PullRequestSynchronizationRequest request,
        ThreadOwnershipSnapshot ownership,
        CancellationToken ct)
    {
        // Archive retention and miss collection share a provider snapshot and keep independent availability checks.
        if (pullRequestFetcher is null || scmConnectionRepository is null)
        {
            return;
        }

        var harvest = CodeInsightHarvestServices.Bind(codeInsightMissHarvester, harvestCoverageRecorder);
        if (reviewArchiveIngestionService is null && harvest is null)
        {
            return;
        }

        string? harvestScope = null;
        var observedAt = DateTimeOffset.UtcNow;
        try
        {
            var connection = await this.ResolveRetentionConnectionAsync(request, ct);
            if (connection is null)
            {
                return;
            }

            var archiveWanted = reviewArchiveIngestionService is not null && connection.StoreThreads;
            var harvestWanted = harvest is not null;
            if (!archiveWanted && !harvestWanted)
            {
                return;
            }

            if (harvestWanted)
            {
                harvestScope = ProviderSourceIdentity.FromReviewSource(
                    request.Provider,
                    providerRegistry.GetSourceIdentityPolicy(request.Provider).SelectCapturedSource(request.ProviderScopePath, connection.HostBaseUrl),
                    providerRegistry.GetSourceIdentityPolicy(request.Provider)).Value;
            }

            // Read only threads; diff retention uses changes fetched by the review itself.
            observedAt = DateTimeOffset.UtcNow;
            var threads = await pullRequestFetcher.FetchThreadsAsync(
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                request.ClientId,
                ct);

            // Resolve provenance once for all consumers in this synchronization pass.
            var passOwnership = await ownership.GetAsync(ct);

            var coverage = new HarvestCoverageState();
            foreach (var thread in threads)
            {
                var evt = BuildThreadUpdatedEvent(request, connection.Id, thread, passOwnership, observedAt) with
                {
                    ProviderScope = harvestScope
                };
                await this.RetainObservedThreadAsync(evt, request.Provider, archiveWanted, harvest, coverage, ct);
            }

            if (harvest is { } completedHarvest)
            {
                await completedHarvest.Coverage.RecordAsync(
                    new CodeInsightPullRequestKey(request.ClientId, request.RepositoryId, request.PullRequestId),
                    harvestScope!, coverage.AllHumanThreadsResolved, observedAt, ct, coverage.AllHumanObservationsRetained);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (harvestScope is not null && harvest is { } failedHarvest)
            {
                await failedHarvest.Coverage.RecordAsync(
                    new(request.ClientId, request.RepositoryId, request.PullRequestId), harvestScope,
                    false, observedAt, ct, enumerationComplete: false);
            }

            logger.LogWarning(
                ex,
                "Thread observation failed for PR {PullRequestId}; continuing without archiving or harvesting.",
                request.PullRequestId);
        }
    }

    private async Task RetainObservedThreadAsync(
        ThreadUpdatedEvent observation, ScmProvider provider, bool archiveWanted, CodeInsightHarvestServices? harvest,
        HarvestCoverageState coverage, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(observation.ThreadId))
        {
            if (ThreadUpdatedEventFactory.IsHumanThread(observation))
            {
                coverage.RecordRetention(false);
            }

            return;
        }

        if (archiveWanted)
        {
            await reviewArchiveIngestionService!.HandleThreadUpdatedAsync(observation, ct);
        }

        if (harvest is not null)
        {
            coverage.Observe(
                observation, providerRegistry.GetCodeReviewPreparationPolicy(provider)
                    .InterpretThreadResolution(observation.Status));
            coverage.RecordRetention(await harvest.Harvester.HandleThreadObservedAsync(observation, ct));
        }
    }

    /// <summary>
    ///     Builds the pass's ownership answer from one provenance read over the whole pull request.
    /// </summary>
    /// <remarks>
    ///     No identity is known here. Nothing on this path holds a live provider connection, and no provider
    ///     persists the identity its token authenticates as. The provider adapter reached through the
    ///     thread-status fetcher contributes the identity from its own handshake into this same instance, so
    ///     consumers that run after it in the pass decide with it too; a pass that never reaches that fetcher
    ///     decides on provenance alone. Keyed on
    ///     <see cref="PullRequestSynchronizationRequest.RepositoryId" />, which is the value a review job for
    ///     this pull request carries and records provenance under.
    /// </remarks>
    private async Task<ThreadOwnershipResolver> ResolveThreadOwnershipAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        if (postedCommentOriginStore is null)
        {
            return ThreadOwnershipResolver.None;
        }

        try
        {
            var provenance = await postedCommentOriginStore.GetJobIdsForPullRequestAsync(
                request.ClientId,
                request.RepositoryId,
                request.PullRequestId,
                ct);
            return ThreadOwnershipResolver.Create(
                provenance,
                ThreadOwnerIdentity.None,
                providerRegistry.GetIdentityPolicy(request.Provider).CommentIdScope);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Provenance is a passive enrichment; a lookup failure must never disrupt the crawl. Fall back
            // to no rows so retained comments are ingested without an originating job.
            logger.LogWarning(
                ex,
                "Comment-origin lookup failed for PR {PullRequestId}; ingesting retained threads without originating jobs.",
                request.PullRequestId);
            return ThreadOwnershipResolver.None;
        }
    }

    private async Task<ClientScmConnectionDto?> ResolveRetentionConnectionAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        if (scmConnectionRepository is null)
        {
            return null;
        }

        var host = request.Host ?? new ProviderHostRef(request.Provider, request.ProviderScopePath);
        var connections = await scmConnectionRepository.GetByClientIdAsync(request.ClientId, ct);

        return connections
            .Where(connection => connection.IsActive
                                 && connection.ProviderFamily == host.Provider
                                 && providerRegistry.GetConnectionConfigurationPolicy(host.Provider)
                                     .MatchesObservedConnectionHost(connection.HostBaseUrl, host.HostBaseUrl))
            // Prefer the most specific host match when several connections share an authority.
            .OrderByDescending(connection => connection.HostBaseUrl.Length)
            .FirstOrDefault();
    }

    private static ThreadUpdatedEvent BuildThreadUpdatedEvent(
        PullRequestSynchronizationRequest request,
        Guid connectionId,
        PrCommentThread thread,
        ThreadOwnershipResolver ownership,
        DateTimeOffset observedAt)
    {
        return ThreadUpdatedEventFactory.Build(
            request.ClientId,
            connectionId,
            request.RepositoryId,
            request.PullRequestId,
            thread,
            ownership, observedAt);
    }

    /// <summary>
    ///     Holds the pass's ownership answer so the provenance behind it is read at most once, and only when
    ///     something actually asks.
    /// </summary>
    private sealed class ThreadOwnershipSnapshot(
        PullRequestSynchronizationService service,
        PullRequestSynchronizationRequest request)
    {
        private ThreadOwnershipResolver? _ownership;

        public async Task<ThreadOwnershipResolver> GetAsync(CancellationToken ct)
        {
            return this._ownership ??= await service.ResolveThreadOwnershipAsync(request, ct);
        }
    }

    private async Task UpdateLastSeenStatusesAsync(
        ReviewPrScan existingScan,
        IReadOnlyList<PrThreadStatusEntry> currentThreads,
        CancellationToken ct)
    {
        if (prScanRepository is null)
        {
            return;
        }

        var statusByThreadId = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var thread in currentThreads)
        {
            if (string.IsNullOrWhiteSpace(thread.ThreadId))
            {
                continue;
            }

            statusByThreadId[thread.ThreadId] = thread.Status;
        }

        if (statusByThreadId.Count == 0)
        {
            return;
        }

        await prScanRepository.SetLastSeenStatusesAsync(
            existingScan.ClientId,
            existingScan.OrganizationUrl,
            existingScan.ProjectId,
            existingScan.RepositoryId,
            existingScan.PullRequestId,
            statusByThreadId,
            ct);
    }

    private static PullRequestSynchronizationOutcome CreateNoReviewChangesOutcome(
        PullRequestSynchronizationRequest request,
        int iterationId)
    {
        return new PullRequestSynchronizationOutcome(
            PullRequestSynchronizationReviewDecision.NoReviewChanges,
            PullRequestSynchronizationLifecycleDecision.None,
            [
                $"Skipped review intake for PR #{request.PullRequestId} at iteration {iterationId} because no new changes were detected via {request.SummaryLabel}.",
            ]);
    }

    private static PullRequestSynchronizationOutcome CreateFailedAwaitingRestartOutcome(
        PullRequestSynchronizationRequest request,
        int iterationId)
    {
        return new PullRequestSynchronizationOutcome(
            PullRequestSynchronizationReviewDecision.FailedAwaitingRestart,
            PullRequestSynchronizationLifecycleDecision.None,
            [
                $"Skipped automatic re-review for PR #{request.PullRequestId} at iteration {iterationId} because a prior review failed at this revision and the pull request has not been updated; a manual restart is required (via {request.SummaryLabel}).",
            ]);
    }

    /// <summary>
    ///     Reports whether review admission already refused this pull request head under the bounds the client
    ///     has now.
    /// </summary>
    /// <remarks>
    ///     A refused review is the review of its head. The head measures the same on every attempt, so a
    ///     second job would be refused again after transferring the repository and would post a second notice.
    ///     An administrator who raises a bound changes the bounds recorded on the refusal, and the head is then
    ///     reviewed again without waiting for a new commit. A refusal recorded before the bounds were stored
    ///     carries none, and the head stays refused until it changes or an operator restarts the job.
    /// </remarks>
    /// <param name="request">The synchronization request.</param>
    /// <param name="iterationId">The iteration the request resolved.</param>
    /// <param name="ct">The cancellation token.</param>
    private async Task<bool> WasAdmissionRefusedAtThisRevisionAsync(
        PullRequestSynchronizationRequest request,
        int iterationId,
        CancellationToken ct)
    {
        var refused = await jobs.GetLatestRefusedAdmissionAsync(
            request.ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            ct);
        if (refused is null)
        {
            return false;
        }

        var revisionKey = ReviewRevisionKeys.GetStoredKey(request.ReviewRevision, iterationId);
        if (!string.Equals(refused.StoredRevisionKey, revisionKey, StringComparison.Ordinal))
        {
            return false;
        }

        if (refused.PolicyFingerprint is null || clientRegistry is null)
        {
            return true;
        }

        var policy = await clientRegistry.GetReviewAdmissionPolicyAsync(request.ClientId, ct)
                     ?? ReviewAdmissionPolicy.None;
        return string.Equals(refused.PolicyFingerprint, policy.Fingerprint, StringComparison.Ordinal);
    }

    private static PullRequestSynchronizationOutcome CreateAdmissionRefusedOutcome(
        PullRequestSynchronizationRequest request,
        int iterationId)
    {
        return new PullRequestSynchronizationOutcome(
            PullRequestSynchronizationReviewDecision.AdmissionRefusedAtThisRevision,
            PullRequestSynchronizationLifecycleDecision.None,
            [
                $"Skipped automatic re-review for PR #{request.PullRequestId} at iteration {iterationId} because review admission refused this revision under the limits the client has now (via {request.SummaryLabel}).",
            ]);
    }

    private static PullRequestSynchronizationOutcome CreateSubsequentIncrementSkippedOutcome(
        PullRequestSynchronizationRequest request,
        string revisionKey,
        string engagedRevisionKey)
    {
        return new PullRequestSynchronizationOutcome(
            PullRequestSynchronizationReviewDecision.SubsequentIncrementSkipped,
            PullRequestSynchronizationLifecycleDecision.None,
            [
                $"Skipped review intake for PR #{request.PullRequestId} at revision {revisionKey} because this client already has a review at revision {engagedRevisionKey} and reviews only the first increment (via {request.SummaryLabel}).",
            ]);
    }

    private static bool HasNewReviewerThreadReplies(
        IReadOnlyList<PrThreadStatusEntry> currentThreads,
        ReviewPrScan? scan)
    {
        foreach (var thread in currentThreads)
        {
            // A provider that groups its threads client-side hands back no identifier, so nothing stored can
            // be matched against it. Treating that as an unseen thread would report new replies on every
            // cycle and queue a pass that has nothing to key its progress on.
            if (string.IsNullOrWhiteSpace(thread.ThreadId))
            {
                continue;
            }

            var stored = scan?.Threads.FirstOrDefault(candidate =>
                string.Equals(candidate.ThreadId, thread.ThreadId, StringComparison.Ordinal));
            if (stored is null)
            {
                return true;
            }

            if (thread.NonReviewerReplyCount > stored.LastSeenReplyCount)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<string> ResolveReviewPipelineProfileIdAsync(
        PullRequestSynchronizationRequest request,
        CancellationToken ct)
    {
        string? configuredProfileId = null;
        if (clientRegistry is not null)
        {
            configuredProfileId = await clientRegistry.GetDefaultReviewPipelineProfileIdAsync(request.ClientId, ct);
        }

        return string.IsNullOrWhiteSpace(configuredProfileId)
            ? ReviewPipelineProfileCatalog.FileByFileBalancedProfileId
            : configuredProfileId;
    }

    /// <summary>
    ///     Reuses one successful reviewer-thread observation within a synchronization pass.
    /// </summary>
    /// <remarks>
    ///     Failed reads can retry until provider preparation is complete. Protected completion replays the last
    ///     failure without requesting provider data.
    /// </remarks>
    private sealed class ReviewerThreadStatusSnapshot(
        PullRequestSynchronizationRequest request,
        ThreadOwnershipSnapshot ownership,
        PullRequestThreadSnapshot? observation = null)
    {
        private IReadOnlyList<PrThreadStatusEntry>? threads = observation?.ReadFailure is null ? observation?.ReviewerThreads : null;
        private ExceptionDispatchInfo? _lastFailure;
        private bool _frozen;
        public bool HasObservation => this.threads is not null;
        public bool IsUnobservedAfterPreparation => this._frozen && this.threads is null && this._lastFailure is null;
        public DateTimeOffset ObservedAt { get; private set; } = observation?.ObservedAt ?? default;

        public void Freeze() => this._frozen = true;

        /// <param name="fetcher">
        ///     Supplied per call because it is optional on the service and each consumer null-checks it
        ///     before reaching here. What the snapshot identifies is fixed at construction.
        /// </param>
        /// <param name="ct">Cancels the fetch.</param>
        /// <returns>ProPR's threads for this pass.</returns>
        public async Task<IReadOnlyList<PrThreadStatusEntry>> GetAsync(
            IReviewerThreadStatusFetcher fetcher,
            CancellationToken ct)
        {
            if (observation?.ReadFailure is not null)
            {
                ExceptionDispatchInfo.Capture(observation.ReadFailure).Throw();
            }

            if (this.threads is not null)
            {
                return this.threads;
            }

            if (this._frozen)
            {
                this._lastFailure?.Throw();
                throw new InvalidOperationException("Thread statuses were not observed during provider preparation.");
            }

            var passOwnership = await ownership.GetAsync(ct);
            this.ObservedAt = DateTimeOffset.UtcNow;
            try
            {
                this.threads = await fetcher.GetReviewerThreadStatusesAsync(
                    request.ProviderScopePath,
                    request.ProviderProjectKey,
                    request.RepositoryId,
                    request.PullRequestId,
                    passOwnership,
                    request.ClientId,
                    ct);
            }
            catch (Exception ex)
            {
                this._lastFailure = ExceptionDispatchInfo.Capture(ex);
                throw;
            }

            return this.threads;
        }
    }

    /// <summary>
    ///     What the thread-pass trigger decided, kept apart from the file pass's decision so a caller
    ///     following one is never handed the other's job.
    /// </summary>
    /// <param name="Decision">The thread pass's own decision.</param>
    /// <param name="JobId">The thread pass this synchronization settled on, when it reached one.</param>
    /// <param name="ActionSummary">An operator-visible sentence, or null when there is nothing to say.</param>
    private sealed record ThreadPassTriggerResult(
        PullRequestSynchronizationThreadPassDecision Decision,
        Guid? JobId,
        string? ActionSummary)
    {
        public static ThreadPassTriggerResult None { get; } = new(
            PullRequestSynchronizationThreadPassDecision.None,
            null,
            null);

        public static ThreadPassTriggerResult NotDue { get; } = new(
            PullRequestSynchronizationThreadPassDecision.NotDue,
            null,
            null);

        public static ThreadPassTriggerResult ResolutionDisabled { get; } = new(
            PullRequestSynchronizationThreadPassDecision.ResolutionDisabled,
            null,
            null);

        public static ThreadPassTriggerResult ProviderUnsupported { get; } = new(
            PullRequestSynchronizationThreadPassDecision.ProviderUnsupported,
            null,
            null);

        public PullRequestSynchronizationOutcome ApplyTo(PullRequestSynchronizationOutcome outcome)
        {
            return outcome with
            {
                ThreadPassDecision = this.Decision,
                ThreadPassJobId = this.JobId,
                ActionSummaries = this.ActionSummary is null
                    ? outcome.ActionSummaries
                    : [.. outcome.ActionSummaries, this.ActionSummary],
            };
        }
    }

    private sealed record ActiveJobReconciliationResult(
        PullRequestSynchronizationOutcome? DuplicateOutcome,
        PullRequestSynchronizationLifecycleDecision LifecycleDecision,
        IReadOnlyList<string> ActionSummaries)
    {
        public static ActiveJobReconciliationResult None { get; } = new(
            null,
            PullRequestSynchronizationLifecycleDecision.None,
            []);
    }
}
