// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using MeisterDev.ProPR.Api.Telemetry;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Extensibility.Execution;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Api.Workers;

/// <summary>Background worker that pulls pending jobs and runs reviews.</summary>
public sealed partial class ReviewJobWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkerOptions> workerOptions,
    IOptions<ReviewLeaseOptions> leaseOptions,
    ReviewJobMetrics metrics,
    IReviewJobCancellationRegistry cancellationRegistry,
    TimeProvider timeProvider,
    ILogger<ReviewJobWorker> logger,
    // Optional: an installation with no database never dispatches to a runner, and the offline harness
    // composes this worker without the runner surface at all.
    IRunnerJobBudgetRegistry? budgets = null,
    IRunnerWorkspaceRegistry? workspaceRegistry = null,
    IRunnerJobToolsRegistry? toolsRegistry = null,
    RunnerRelayReplayCache? relayReplays = null,
    RunnerSubmissionLedger? submissions = null) : BackgroundService
{
    /// <summary>
    ///     Identity this process stamps on the leases it holds. Machine name and process id together are
    ///     enough to tell two replicas apart, and enough for an operator to find the host holding a job.
    /// </summary>
    private static readonly string LeaseOwnerIdentity =
        $"{Environment.MachineName}:{Environment.ProcessId}";

    private readonly ConcurrentDictionary<Guid, Task> _inflight = new();
    private DateTimeOffset _lastReclaimSweepAt = DateTimeOffset.MinValue;

    /// <summary>
    ///     Whether the last cycle to run found the installation at its concurrent-review ceiling. Read and
    ///     written only from the single worker loop.
    /// </summary>
    private bool _atConcurrencyCeiling;

    /// <summary>
    ///     How many cycles in a row failed with an exception. Read and written only from the single worker loop.
    /// </summary>
    private int _consecutiveFailedCycles;

    private TaskCompletionSource _startedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>True while the worker loop is active.</summary>
    public bool IsRunning { get; private set; }

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        this._startedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await base.StartAsync(cancellationToken);
        await this._startedSignal.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Main loop that polls for pending jobs and schedules processing.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        this.IsRunning = true;
        LogWorkerStarted(logger);
        this._startedSignal.TrySetResult();

        if (workerOptions.Value.RetiredStuckJobTimeoutMinutes is { } retiredTimeout)
        {
            LogRetiredStuckJobTimeoutIgnored(logger, retiredTimeout);
        }

        // Take back anything this or another host abandoned before entering the main loop. A job left
        // processing by a host that died is identified by its expired lease, not by how long it has been
        // running, so a review that is simply long is never touched.
        await this.ReclaimExpiredLeasesAsync(CancellationToken.None);

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(workerOptions.Value.PollIntervalMilliseconds));

        try
        {
            // After a failed cycle the next cycle starts when the wait after the failure ends, without waiting for a
            // further tick of the timer.
            var succeeded = await this.RunCycleKeepingTheWorkerAliveAsync(stoppingToken);
            while (!succeeded || await timer.WaitForNextTickAsync(stoppingToken))
            {
                succeeded = await this.RunCycleKeepingTheWorkerAliveAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the host cancels the stopping token during shutdown; the finally block below drains in-flight work.
        }
        finally
        {
            this.IsRunning = false;
            if (this._inflight.Count > 0)
            {
                try
                {
                    await Task.WhenAll(this._inflight.Values);
                }
                catch (Exception ex)
                {
                    LogShutdownDrainError(logger, ex);
                }
            }

            LogWorkerStopped(logger);
        }
    }

    /// <summary>
    ///     Runs one cycle and keeps the worker running when the cycle fails. An exception that leaves
    ///     <see cref="ExecuteAsync" /> stops the host, and with it the API and every other background service. A
    ///     cycle that fails while the host is not stopping, for example because the database refused a connection or
    ///     a command timed out, is therefore logged, and the worker waits before the next cycle. The wait doubles with
    ///     each consecutive failure up to one minute, so a database outage produces one log entry and one connection
    ///     attempt per wait and not one per poll interval.
    /// </summary>
    /// <returns>True when the cycle succeeded; false when it failed and the wait after the failure has ended.</returns>
    private async Task<bool> RunCycleKeepingTheWorkerAliveAsync(CancellationToken stoppingToken)
    {
        try
        {
            await this.RunCycleAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // The filter also takes an OperationCanceledException that a command timeout raises while the host
            // keeps running. During shutdown every exception goes on to the loop, which ends on the cancellation.
            this._consecutiveFailedCycles++;
            var delay = DelayAfterFailedCycles(this._consecutiveFailedCycles);
            LogCycleFailed(logger, this._consecutiveFailedCycles, delay, ex);
            await Task.Delay(delay, timeProvider, stoppingToken);
            return false;
        }

        if (this._consecutiveFailedCycles > 0)
        {
            LogCyclesRecovered(logger, this._consecutiveFailedCycles);
            this._consecutiveFailedCycles = 0;
        }

        return true;
    }

    /// <summary>
    ///     The wait after the given number of consecutive failed cycles: one second after the first failure, doubled
    ///     after each further failure, and at most one minute.
    /// </summary>
    internal static TimeSpan DelayAfterFailedCycles(int consecutiveFailedCycles) =>
        TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Clamp(consecutiveFailedCycles - 1, 0, 6)));

    private async Task RunCycleAsync(CancellationToken stoppingToken)
    {
        if (DateTimeOffset.UtcNow - this._lastReclaimSweepAt >= leaseOptions.Value.ReclaimSweepInterval)
        {
            await this.ReclaimExpiredLeasesAsync(stoppingToken);
        }

        // A saturated installation reaches its ceiling on every cycle, and the cycle runs at the poll
        // interval. Reporting is therefore gated on the transition into saturation: the flag is cleared
        // here and set again below by whichever check finds the ceiling full, so the report is one line per
        // saturation rather than one per poll, and a later saturation is reported again.
        var wasAtConcurrencyCeiling = this._atConcurrencyCeiling;
        this._atConcurrencyCeiling = false;

        using var tickScope = scopeFactory.CreateScope();
        var jobRepository = tickScope.ServiceProvider.GetRequiredService<IReviewJobExecutionStore>();
        var leaseStore = tickScope.ServiceProvider.GetRequiredService<IReviewJobLeaseStore>();
        // Resolved once per tick, so every candidate in this cycle is judged against the same ceiling. A host
        // composed without the licensing surface, as the offline harness is, has no resolver and claims
        // uncapped.
        var limitResolver = tickScope.ServiceProvider.GetService<ILicenseLimitResolver>();
        var ceiling = limitResolver is null
            ? null
            : ConcurrentReviewCeiling.From(await limitResolver.ResolveAsync(LicenseLimitKey.ConcurrentReviews, stoppingToken));
        // The per-replica clamp comes from the same resolution: one replica never runs more at once than the
        // installation-wide ceiling allows. The capped claim below enforces the ceiling across every replica.
        // This clamp bounds what this replica starts.
        var maxConcurrentReviewJobs = ceiling is null
            ? workerOptions.Value.MaxConcurrentReviewJobs
            : Math.Min(workerOptions.Value.MaxConcurrentReviewJobs, ceiling.Cap);
        // Where a review may run is decided per candidate below rather than here, because runners are
        // scoped to clients and the installation is not. One tenant running runners must not stop every
        // other tenant's reviews: those jobs can never be offered to a runner outside their tenant, so
        // suppressing them here too would leave them pending forever while the fleet looks healthy.
        // Read once per tick so every candidate is judged against the same snapshot.
        var fleetMonitor = tickScope.ServiceProvider.GetService<IRunnerFleetMonitor>();
        var fleet = fleetMonitor is null ? null : await fleetMonitor.GetStatusAsync(stoppingToken);
        if (fleet?.Stall is not null)
        {
            LogQueueStalled(
                logger,
                fleet.Stall.Cause.ToString(),
                fleet.Stall.PendingJobCount,
                fleet.Stall.OldestPendingSince,
                fleet.Stall.Detail ?? string.Empty);
        }

        if (ceiling is not null)
        {
            // Ends the candidate scan when the installation already meets its ceiling. Read once per tick
            // rather than once per candidate, so every candidate in this cycle is judged against the same
            // count. The count decides nothing on its own: the capped claim below enforces the ceiling, and a
            // replica that claims after this read makes it stale.
            var processingJobCount = await jobRepository.CountProcessingJobsAsync(stoppingToken);
            if (processingJobCount >= ceiling.Cap)
            {
                this._atConcurrencyCeiling = true;
                if (!wasAtConcurrencyCeiling)
                {
                    LogConcurrencyCeilingReached(logger, processingJobCount, ceiling.Cap);
                }

                return;
            }
        }

        // A hold set by review admission resolves on its own: the jobs whose window has passed go back to the
        // queue at the start of the tick, so they are candidates again without an operator restarting them.
        await jobRepository.ReleaseDueAdmissionHoldsAsync(timeProvider.GetUtcNow(), stoppingToken);

        var budgetCapsProvider = tickScope.ServiceProvider.GetService<IBudgetCapsProvider>();
        var spendAccumulator = tickScope.ServiceProvider.GetService<IReviewSpendAccumulator>();
        var budgetEventPublisher = tickScope.ServiceProvider.GetService<IBudgetEventPublisher>();
        var clientRegistry = tickScope.ServiceProvider.GetService<IClientRegistry>();
        var executionAdmission = tickScope.ServiceProvider.GetService<IExecutionAdmission>();

        // Whether a client's pass list forces in-process execution, read once per client per tick: the
        // same client tends to fill a window with many jobs.
        var requiresInProcessByClient = new Dictionary<Guid, bool>();

        // The window is bounded, and the fleet skip can fill it entirely with jobs this process must
        // leave for runners. Paging past such a window is what keeps one tenant's runner-backed backlog
        // from starving a tenant with no runner at all: a single window simply never reached their jobs.
        DateTimeOffset? windowCursor = null;
        for (var window = 0; window < MaxClaimWindowsPerCycle; window++)
        {
            var candidates = await leaseStore.GetClaimCandidatesAsync(
                leaseOptions.Value.ClaimCandidateLimit,
                windowCursor,
                stoppingToken);
            if (candidates.Count == 0)
            {
                break;
            }

            var everyCandidateLeftForRunners = true;
            var stopScanning = false;
            foreach (var job in candidates)
            {
                // Active runner scope determines where a client's jobs execute. Jobs blocked by runner tag
                // or contract requirements stay in the runner queue to preserve that execution boundary.
                if (fleet is not null && !fleet.MayExecuteInProcess(job.ClientId))
                {
                    // One deliberate exception: a publishing pr_wide pass never dispatches to a runner,
                    // so leaving such a job for a runner would leave it un-reviewed while every lease
                    // offer refuses its manifest. Running it here is recorded in the log, because an
                    // operator relying on runner isolation should see each review that ran locally.
                    if (!await RequiresInProcessExecutionAsync(job.ClientId))
                    {
                        continue;
                    }

                    LogPrWideRunsInProcess(logger, job.Id, job.ClientId);
                }

                everyCandidateLeftForRunners = false;

                if (this._inflight.Count >= maxConcurrentReviewJobs)
                {
                    // Bounded parallelism: cap how many reviews run at once so a burst of pending jobs
                    // cannot fan out into an unbounded memory/CPU multiplier. The overflow stays Pending
                    // and is claimed on later cycles as in-flight work drains below the cap. This number is
                    // the lower of the configured cap and the resolved ceiling, so it also holds a replica
                    // below the installation-wide ceiling. A ceiling of zero makes this number zero, so the
                    // claim below is never reached with a cap the store refuses.
                    stopScanning = true;
                    break;
                }

                if (clientRegistry is not null)
                {
                    // The push-burst bound is the one admission dimension that needs no diff, so it is decided
                    // here, beside the budget admission, before a workspace is prepared for the job.
                    try
                    {
                        var burstHold = await EvaluateBurstHoldAsync(clientRegistry, jobRepository, job, timeProvider.GetUtcNow(), stoppingToken);
                        if (burstHold is { } admissibleAt)
                        {
                            await jobRepository.SetAdmissionHeldAsync(job.Id, admissibleAt, stoppingToken);
                            LogAdmissionHeld(logger, job.Id, job.PullRequestId, admissibleAt);
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A registry or database outage while one candidate is being weighed, or while the
                        // hold it decided on is written, leaves that job pending for a later tick. Letting the
                        // failure out of this loop ends the background service, and every pending job then
                        // waits for the host to restart it.
                        LogAdmissionUndecided(logger, job.Id, job.PullRequestId, ex);
                        continue;
                    }
                }

                if (budgetCapsProvider is not null && spendAccumulator is not null)
                {
                    var breach = await EvaluateAdmissionBreachAsync(budgetCapsProvider, spendAccumulator, job, stoppingToken);
                    if (breach is not null)
                    {
                        // A soft or hard cap is already reached, so this new review is held rather than
                        // started. It runs only when an operator restarts it after freeing budget. There is
                        // no automatic resume.
                        await jobRepository.SetBudgetHeldAsync(job.Id, breach.Scope, breach.CapKind, breach.ThresholdUsd, breach.SpentUsd, stoppingToken);
                        if (budgetEventPublisher is not null)
                        {
                            await budgetEventPublisher.PublishAsync(
                                BudgetEventNotification.FromBreach(breach, job.ClientId, job.Id, job.PullRequestId, job.IterationId),
                                stoppingToken);
                        }

                        continue;
                    }
                }

                // Asked after the native limits, so a review a budget or the burst bound already holds does not
                // reach the execution authority. Without a registered authority this asks nothing.
                if (executionAdmission is { IsActive: true })
                {
                    try
                    {
                        var admission = await executionAdmission.AdmitQueuedReviewAsync(
                            job,
                            jobRepository,
                            () => tickScope.ServiceProvider.GetService<IReviewAdmissionNotice>(),
                            stoppingToken);
                        if (admission.Outcome != AdmissionOutcome.Allow)
                        {
                            LogExecutionAuthorityDecision(logger, job.Id, job.PullRequestId, admission.Outcome, admission.Reason ?? string.Empty);
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The same outcome as an undecided burst hold: the job stays queued for a later tick.
                        LogAdmissionUndecided(logger, job.Id, job.PullRequestId, ex);
                        continue;
                    }
                }

                // The claim stamps the lease in the same statement that moves the status, so a loser here gets
                // no lease back and moves on to the next candidate. Under a ceiling the claim also carries
                // that ceiling, which only the store can enforce: it has to admit one claimant at a time and
                // count inside that admission. An unlimited ceiling takes the uncapped claim, because the
                // admission would serialize every claim installation-wide and enforce nothing.
                ReviewJobLease? lease;
                if (ceiling is null)
                {
                    lease = await leaseStore.TryClaimAsync(
                        job.Id,
                        LeaseOwnerIdentity,
                        leaseOptions.Value.LeaseDuration,
                        stoppingToken);
                }
                else
                {
                    var capped = await leaseStore.TryClaimWithinProcessingCapAsync(
                        job.Id,
                        LeaseOwnerIdentity,
                        leaseOptions.Value.LeaseDuration,
                        ceiling.Cap,
                        stoppingToken);
                    if (capped.Outcome == ReviewJobCappedClaimOutcome.AtCapacity)
                    {
                        // The ceiling is full, so no other candidate can be claimed either this tick.
                        this._atConcurrencyCeiling = true;
                        if (!wasAtConcurrencyCeiling)
                        {
                            if (capped.ProcessingCount is { } observed)
                            {
                                LogConcurrencyCeilingReached(logger, observed, capped.Cap ?? ceiling.Cap);
                            }
                            else
                            {
                                LogConcurrencyCeilingReachedWithoutCount(logger, capped.Cap ?? ceiling.Cap);
                            }
                        }

                        stopScanning = true;
                        break;
                    }

                    if (capped.Outcome == ReviewJobCappedClaimOutcome.TenantAtCapacity)
                    {
                        LogTenantAtConcurrencyCap(logger, job.Id, capped.TenantId, capped.Cap);
                    }

                    lease = capped.Lease;
                }

                // No lease means that another host claimed the job first or that the job's tenant runs as many
                // reviews as its own cap allows. The job stays pending in both cases, and the jobs of other
                // tenants in this window are still claimed.
                if (lease is null)
                {
                    continue;
                }

                var capturedJob = job;
                var task = this.ProcessJobSafeAsync(capturedJob, lease, stoppingToken);
                this._inflight[capturedJob.Id] = task;
                _ = task.ContinueWith(
                    t => this._inflight.TryRemove(capturedJob.Id, out _),
                    TaskScheduler.Default);
            }

            // Deeper windows are only for the starvation case. A window with anything claimable in it is
            // this cycle's work; the next cycle starts from the front again.
            if (stopScanning || !everyCandidateLeftForRunners || candidates.Count < leaseOptions.Value.ClaimCandidateLimit)
            {
                break;
            }

            windowCursor = candidates[^1].SubmittedAt;
        }

        async Task<bool> RequiresInProcessExecutionAsync(Guid clientId)
        {
            if (clientRegistry is null)
            {
                return false;
            }

            if (requiresInProcessByClient.TryGetValue(clientId, out var known))
            {
                return known;
            }

            var requires = false;
            try
            {
                var settings = await clientRegistry.GetReviewSettingsAsync(clientId, stoppingToken)
                               ?? ClientReviewSettings.Default;
                requires = settings.Behaviour.ReviewPasses.Any(pass =>
                    !pass.Shadow && string.Equals(pass.Scope, ReviewPassScope.PrWide, StringComparison.Ordinal));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unreadable configuration keeps the current behaviour of leaving the job for a runner,
                // rather than turning a failed configuration read into a worker crash or an unexpected
                // local execution.
                LogPassListUnreadable(logger, clientId, ex);
            }

            requiresInProcessByClient[clientId] = requires;
            return requires;
        }
    }

    /// <summary>
    ///     How many claim windows one cycle may page through when every candidate so far was left for a
    ///     runner. Bounds the sweep the way the window bounds a single read.
    /// </summary>
    private const int MaxClaimWindowsPerCycle = 20;

    /// <summary>
    ///     When this job becomes admissible, or null when its pull request is under its hourly number of
    ///     reviews. A pull request that has already started that many reviews within the hour waits for the
    ///     window to pass instead of being refused, because the next push would otherwise be refused too.
    /// </summary>
    private static async Task<DateTimeOffset?> EvaluateBurstHoldAsync(
        IClientRegistry clientRegistry,
        IReviewJobExecutionStore jobRepository,
        ReviewJob job,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // A registry that answers nothing leaves the review unbounded, as an unconfigured client is.
        var settings = await clientRegistry.GetReviewSettingsAsync(job.ClientId, ct) ?? ClientReviewSettings.Default;
        var policy = settings.Admission;
        if (policy.MaxReviewsPerPullRequestPerHour is null)
        {
            return null;
        }

        // Counting the window and then admitting is not one atomic step, and it does not have to be: an
        // installation runs one API instance, and this loop evaluates its candidates one after another, so no
        // second evaluator of the same pull request can be inside the gap. The claim earlier in the tick is
        // coordinated across hosts because runners claim jobs too, which says nothing about this decision:
        // admission is evaluated here, on the single host that intakes reviews. Running several API instances
        // is later work, and this count is one of the things it has to settle.
        var window = await jobRepository.GetSubmissionWindowAsync(
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            now - ReviewAdmissionEvaluator.BurstWindow,
            job.Id,
            ct);

        var decision = ReviewAdmissionEvaluator.Evaluate(
            policy,
            new ReviewAdmissionMeasurement(
                ReviewsStartedInWindow: window.Count,
                OldestReviewSubmittedInWindow: window.OldestSubmittedAt),
            now);
        return decision.Outcome == ReviewAdmissionOutcome.Hold ? decision.AdmissibleAt : null;
    }

    private static async Task<BudgetBreach?> EvaluateAdmissionBreachAsync(
        IBudgetCapsProvider budgetCapsProvider,
        IReviewSpendAccumulator spendAccumulator,
        ReviewJob job,
        CancellationToken ct)
    {
        var caps = await budgetCapsProvider.GetCapsAsync(job.ClientId, ct);
        if (!caps.AnyConfigured)
        {
            return null;
        }

        var baseline = await spendAccumulator.GetBaselineAsync(
            ReviewSpendSubject.For(job),
            DateOnly.FromDateTime(DateTime.UtcNow),
            ct);
        return BudgetEvaluator.FindAdmissionBreach(
            caps,
            baseline.ClientMonthToDate.KnownUsd,
            baseline.PullRequest.KnownUsd,
            baseline.Increment.KnownUsd,
            baseline.TenantMonthToDate.KnownUsd);
    }

    /// <summary>Processes a single job safely, handling exceptions and cancellations.</summary>
    private async Task ProcessJobSafeAsync(ReviewJob job, ReviewJobLease lease, CancellationToken stoppingToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var outcome = "completed";
        using var activity = ReviewJobTelemetry.StartActivity(
            "review_job.process",
            provider: job.Provider,
            clientId: job.ClientId);
        activity?.SetTag("review_job.id", job.Id.ToString("D"));
        activity?.SetTag("review_job.pull_request_id", job.PullRequestId);
        activity?.SetTag("review_job.iteration_id", job.IterationId);

        using var logScope = logger.BeginScope(
            new Dictionary<string, object?>
            {
                [ReviewJobTelemetry.ScmProviderTagName] = ReviewJobTelemetry.ToProviderTag(job.Provider),
                [ReviewJobTelemetry.ClientIdTagName] = job.ClientId.ToString("D"),
                ["review_job_id"] = job.Id.ToString("D"),
            });

        using var scope = scopeFactory.CreateScope();
        var jobRepository = scope.ServiceProvider.GetRequiredService<IReviewJobExecutionStore>();

        // The heartbeat gets its own scope. It renews on a timer while the pipeline is working, and the two
        // would otherwise be using one scoped database context from two threads at once.
        using var heartbeatScope = scopeFactory.CreateScope();
        var leaseStore = heartbeatScope.ServiceProvider.GetRequiredService<IReviewJobLeaseStore>();

        // Register a per-job cancellation source and run the review under a token linked to it, the
        // host-shutdown token, and loss of the lease. A manual stop cancels the first; shutdown cancels the
        // second; the third fires when this host can no longer prove it still owns the job. The catches below
        // tell them apart, because each one finalizes the job differently.
        var jobCancellationToken = cancellationRegistry.Register(job.Id);
        await using var heartbeat = ReviewJobLeaseHeartbeat.Start(
            lease,
            leaseStore,
            leaseOptions.Value,
            timeProvider,
            logger,
            stoppingToken);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            jobCancellationToken,
            heartbeat.LeaseLost);

        try
        {
            var orchestrator = scope.ServiceProvider.GetRequiredService<IReviewJobProcessor>();
            await orchestrator.ProcessAsync(job, linkedCts.Token);

            // The pipeline returns normally when one of its status checkpoints, the publication or the completion finds a
            // stop that another instance stored before the heartbeat reported it. The stored status then records the stop,
            // and the job is reported as the heartbeat reports a stop: with the stop's outcome and without a successful
            // activity. Nothing is written, because the stored status already records what happened.
            if (await this.ReadStoredStopOutcomeAsync(jobRepository, job.Id) is { } stopOutcome)
            {
                outcome = stopOutcome;
                LogJobEndedByStoredStop(logger, job.Id, stopOutcome);
            }
            else
            {
                activity?.SetStatus(ActivityStatusCode.Ok);
            }
        }
        catch (OperationCanceledException)
        {
            // Stop renewing before writing anything, so nothing extends a lease this job is done with.
            await heartbeat.DisposeAsync();

            if (heartbeat.IsLeaseLost && !jobCancellationToken.IsCancellationRequested)
            {
                // The heartbeat is the only channel that reaches an execution wherever it runs, so a stop, a
                // supersede, and a budget cut all arrive through it. In every one of those cases the
                // persisted status already says what happened and writing anything here would overwrite it;
                // what the reason changes is how the outcome is attributed and reported.
                outcome = OutcomeFor(heartbeat.StopReason);
                LogJobStopDirective(logger, job.Id, lease.Generation, heartbeat.StopReason);
            }
            else if (jobCancellationToken.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
            {
                // Manual stop by a user: the endpoint already persisted Stopped. Ensure it and do NOT reset to
                // Pending, which would resurrect a job the user halted. The store stops only a job whose stored
                // status is still active, so a stopped job stays stopped and a finished one keeps its outcome.
                outcome = "stopped";
                LogJobStoppedByUser(logger, job.Id);
                await jobRepository.SetStoppedAsync(job.Id, CancellationToken.None);
            }
            else
            {
                // Host shutdown, drain, or scale-in. Handing the lease back deliberately returns the job to
                // the queue and is distinguishable from an expiry, so a planned restart is never charged
                // against the job as an abandonment.
                outcome = "released";
                await leaseStore.TryReleaseAsync(lease, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            await heartbeat.DisposeAsync();
            outcome = "failed";
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("error.type", ex.GetType().FullName ?? ex.GetType().Name);
            LogJobProcessingError(logger, job.Id, ex);
            await jobRepository.SetFailedAsync(job.Id, ex.Message, stoppingToken);
        }
        finally
        {
            cancellationRegistry.Remove(job.Id);
            stopwatch.Stop();
            activity?.SetTag("review_job.outcome", outcome);
            metrics.RecordJobDuration(job.Provider, stopwatch.Elapsed.TotalSeconds, outcome);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "ReviewJobWorker started")]
    private static partial void LogWorkerStarted(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The execution authority answered {Outcome} ({Reason}) for review job {JobId} on pull request {PullRequestId}")]
    private static partial void LogExecutionAuthorityDecision(
        ILogger logger,
        Guid jobId,
        int pullRequestId,
        AdmissionOutcome outcome,
        string reason);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Review job {JobId} for pull request {PullRequestId} is held until {AdmissibleAt} because the pull request reached its hourly review limit")]
    private static partial void LogAdmissionHeld(ILogger logger, Guid jobId, int pullRequestId, DateTimeOffset admissibleAt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Review admission could not be evaluated for review job {JobId} on pull request {PullRequestId}; the job stays queued")]
    private static partial void LogAdmissionUndecided(ILogger logger, Guid jobId, int pullRequestId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "WORKER_STUCK_JOB_TIMEOUT_MINUTES is set to {Minutes} and is ignored. Review jobs are now kept "
            + "alive by a lease rather than failed for their age; configure REVIEW_LEASE_DURATION_SECONDS "
            + "and REVIEW_LEASE_HEARTBEAT_INTERVAL_SECONDS instead.")]
    private static partial void LogRetiredStuckJobTimeoutIgnored(ILogger logger, int minutes);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "ReviewJobWorker: cycle failed ({ConsecutiveFailedCycles} in a row); the next cycle starts in {Delay}")]
    private static partial void LogCycleFailed(ILogger logger, int consecutiveFailedCycles, TimeSpan delay, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "ReviewJobWorker: a cycle succeeded after {ConsecutiveFailedCycles} failed cycles")]
    private static partial void LogCyclesRecovered(ILogger logger, int consecutiveFailedCycles);

    [LoggerMessage(Level = LogLevel.Information, Message = "ReviewJobWorker stopped")]
    private static partial void LogWorkerStopped(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Review queue is stalled ({Cause}): {PendingJobCount} job(s) pending, oldest since "
            + "{OldestPendingSince}. {Detail}")]
    private static partial void LogQueueStalled(
        ILogger logger,
        string cause,
        int pendingJobCount,
        DateTimeOffset oldestPendingSince,
        string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ReviewJobWorker: error during shutdown drain")]
    private static partial void LogShutdownDrainError(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "ReviewJobWorker: unhandled exception processing job {JobId}")]
    private static partial void LogJobProcessingError(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "ReviewJobWorker: job {JobId} stopped by a user")]
    private static partial void LogJobStoppedByUser(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReviewJobWorker: stopped work on job {JobId} (lease generation {Generation}): {Reason}")]
    private static partial void LogJobStopDirective(
        ILogger logger,
        Guid jobId,
        int generation,
        ReviewJobStopReason reason);

    /// <summary>
    ///     The recorded outcome for each stop reason. Attribution matters: a review halted by an operator, a
    ///     review overtaken by a newer push, and one cut off by a budget are three different things, and
    ///     recording all of them as one hides which is happening.
    /// </summary>
    private static string OutcomeFor(ReviewJobStopReason reason)
    {
        return reason switch
        {
            ReviewJobStopReason.OperatorStop => "stopped",
            ReviewJobStopReason.Superseded => "superseded",
            ReviewJobStopReason.BudgetCapReached => "budget_exceeded",
            ReviewJobStopReason.RegistrationRevoked => "revoked",
            ReviewJobStopReason.MaxDurationExceeded => "duration_exceeded",
            _ => "lease_lost",
        };
    }

    /// <summary>
    ///     The outcome for a job whose pipeline returned normally although its stored status records a stop or a
    ///     supersede, or null for any other job. The two statuses map to the outcomes the heartbeat records for them. The
    ///     pipeline itself writes neither status, so a job that ends with one was halted by a decision made outside the
    ///     pipeline. A cancelled job keeps the outcome "completed", because the pipeline cancels the job itself when the
    ///     pull request was abandoned.
    /// </summary>
    /// <remarks>
    ///     A failed read keeps the outcome "completed" and is logged. The pipeline has already ended the job, and an
    ///     exception from the read would reach the failure handling of the worker, which writes Failed over that end.
    /// </remarks>
    private async Task<string?> ReadStoredStopOutcomeAsync(IReviewJobExecutionStore jobRepository, Guid jobId)
    {
        JobStatus? status;
        try
        {
            status = await jobRepository.GetStatusAsync(jobId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogStoredStatusUnreadable(logger, jobId, ex);
            return null;
        }

        return status switch
        {
            JobStatus.Stopped => OutcomeFor(ReviewJobStopReason.OperatorStop),
            JobStatus.Superseded => OutcomeFor(ReviewJobStopReason.Superseded),
            _ => null,
        };
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "ReviewJobWorker: job {JobId} ended with the outcome {Outcome}: a status checkpoint, the publication or the completion found the stop stored for it")]
    private static partial void LogJobEndedByStoredStop(ILogger logger, Guid jobId, string outcome);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReviewJobWorker: could not read the stored status of job {JobId} after its review ended; its outcome is recorded as completed")]
    private static partial void LogStoredStatusUnreadable(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "ReviewJobWorker: reclaimed job {JobId} after its lease expired at {ExpiredAt}")]
    private static partial void LogJobReclaimed(ILogger logger, Guid jobId, DateTimeOffset expiredAt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "ReviewJobWorker: failed job {JobId}; it lost its lease more often than its reclaim budget allows")]
    private static partial void LogReclaimBudgetExhausted(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "ReviewJobWorker: failed job {JobId}; publication began and did not finish within its timeout")]
    private static partial void LogPublicationTimedOut(ILogger logger, Guid jobId);

    /// <summary>
    ///     Takes back jobs whose lease expired, and fails those whose publication never finished.
    ///     <para>
    ///         This replaces failing jobs by age. Age cannot distinguish a long review from an abandoned
    ///         one, and the exemption that protected a running job was held in the memory of the process
    ///         running it, so a second host would fail another host's healthy review as soon as it crossed
    ///         the timeout. An expired lease states what age cannot: the lease is no longer being renewed.
    ///     </para>
    /// </summary>
    private async Task ReclaimExpiredLeasesAsync(CancellationToken ct)
    {
        this._lastReclaimSweepAt = DateTimeOffset.UtcNow;
        var options = leaseOptions.Value;

        try
        {
            using var scope = scopeFactory.CreateScope();
            var leaseStore = scope.ServiceProvider.GetRequiredService<IReviewJobLeaseStore>();
            var fleetMetrics = scope.ServiceProvider.GetService<RunnerFleetMetrics>();

            var expired = await leaseStore.GetExpiredLeasesAsync(
                options.MaxReclaimsPerSweep,
                options.ReclaimBackoff,
                options.PublicationTimeout,
                ct);

            foreach (var lease in expired)
            {
                var outcome = await leaseStore.TryReclaimAsync(
                    lease,
                    options.MaxConsecutiveReclaims,
                    options.MaxTotalReclaims,
                    ct);

                // Counted whatever the outcome, including the case where another host claimed the job
                // first. A reclaim rate an operator can act on has to include the sweeps that found
                // nothing to do.
                fleetMetrics?.RecordReclaim(outcome);

                switch (outcome)
                {
                    case ReviewJobReclaimOutcome.Requeued:
                        // The previous holder is not returning to this job, so the budget scope this
                        // replica was holding open for it is released with the lease. Without this, a
                        // runner that stops mid-review leaves a scope behind for the life of the process.
                        budgets?.Release(lease.JobId);
                        LogJobReclaimed(logger, lease.JobId, lease.ExpiredAt);
                        break;
                    case ReviewJobReclaimOutcome.FailedOutOfReclaimBudget:
                        budgets?.Release(lease.JobId);
                        LogReclaimBudgetExhausted(logger, lease.JobId);
                        break;
                    case ReviewJobReclaimOutcome.NotReclaimed:
                    default:
                        // The holder recovered and renewed, or another host claimed the job first. Either
                        // way the job has an owner, so this sweep leaves it alone.
                        break;
                }
            }

            foreach (var jobId in await leaseStore.FailTimedOutPublicationsAsync(
                         options.MaxReclaimsPerSweep,
                         options.PublicationTimeout,
                         ct))
            {
                LogPublicationTimedOut(logger, jobId);
            }

            await this.ScrubAbandonedRunnerStateAsync(scope, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "ReviewJobWorker: error during lease-expiry reclaim");
        }
    }

    /// <summary>
    ///     Releases the per-job state this replica still holds for jobs that are no longer executing.
    ///     <para>
    ///         The workspace, the budget scope, the tools, and the submission memory are all process-local,
    ///         and the ordinary release paths run only when the runner reports that it is done. A runner
    ///         that stops responding never reports: its job is reclaimed through the database by whichever
    ///         replica sweeps first, and the replica that served it would keep two full checkouts on disk
    ///         for that job indefinitely. Anything held for a job that is no longer Processing has no
    ///         legitimate caller left, because lease authorization refuses them, so what remains is only
    ///         disk and memory.
    ///     </para>
    /// </summary>
    private async Task ScrubAbandonedRunnerStateAsync(IServiceScope scope, CancellationToken ct)
    {
        if (workspaceRegistry is null)
        {
            return;
        }

        var heldJobIds = workspaceRegistry.RegisteredJobIds;
        if (heldJobIds.Count == 0)
        {
            return;
        }

        var jobRepository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        foreach (var jobId in heldJobIds)
        {
            ct.ThrowIfCancellationRequested();

            var job = jobRepository.GetById(jobId);
            if (job is not null && job.Status == JobStatus.Processing)
            {
                continue;
            }

            await workspaceRegistry.ReleaseAsync(jobId);
            budgets?.Release(jobId);
            toolsRegistry?.Release(jobId);
            relayReplays?.Release(jobId);
            submissions?.Release(jobId);
            LogAbandonedRunnerStateScrubbed(logger, jobId, job?.Status.ToString() ?? "missing");
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Released this replica's workspace and per-job state for job {JobId}, whose status is {Status} and whose runner never released it")]
    private static partial void LogAbandonedRunnerStateScrubbed(ILogger logger, Guid jobId, string status);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Job {JobId} runs in process although client {ClientId} has an active runner: its pass list "
                  + "has a publishing pr_wide entry, which does not dispatch to runners. Make the entry shadow "
                  + "or remove it to keep this client's reviews on its runners")]
    private static partial void LogPrWideRunsInProcess(ILogger logger, Guid jobId, Guid clientId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Could not read the review pass list for client {ClientId}; its jobs stay reserved for runners this cycle")]
    private static partial void LogPassListUnreadable(ILogger logger, Guid clientId, Exception ex);

    // Reported at Information because an installation that has stopped starting reviews is something an
    // operator has to be able to see without turning on debug logging. It is the in-process counterpart of
    // the ceiling refusal a runner lease is counted for. Raised once per saturation rather than once per
    // cycle: the cycle runs at the poll interval, and the condition lasts as long as the saturation does.
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The installation has reached its ceiling of {Cap} concurrent reviews, with {ProcessingCount} "
                  + "executing. Further reviews stay pending until a running one finishes")]
    private static partial void LogConcurrencyCeilingReached(ILogger logger, int processingCount, int cap);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The installation has reached its ceiling of {Cap} concurrent reviews and the store reported "
                  + "no executing count. Further reviews stay pending until a running one finishes")]
    private static partial void LogConcurrencyCeilingReachedWithoutCount(ILogger logger, int cap);

    // Debug, because a tenant at its cap stays there for as long as its running reviews take, and every cycle
    // that meets one of its pending jobs would otherwise write a line.
    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Review job {JobId} stays pending: tenant {TenantId} is at its cap of {Cap} concurrent reviews")]
    private static partial void LogTenantAtConcurrencyCap(ILogger logger, Guid jobId, Guid? tenantId, int? cap);
}
