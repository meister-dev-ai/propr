// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;

/// <summary>
///     Plans and dispatches file-based review work for a PR. This planner owns retry-aware file-result reuse,
///     exclusion handling, deterministic file ordering, concurrency limiting, and aggregation of per-file review
///     failures so the orchestrator can reason in terms of successful dispatch vs. partial failure.
/// </summary>
internal sealed class FileReviewDispatchPlanner(
    IReviewFileResultStore jobRepository,
    IProtocolRecorder protocolRecorder,
    FileReviewer fileReviewer,
    AiReviewOptions options,
    ILogger<FileByFileReviewOrchestrator> logger,
    IBudgetScopeAccessor? budgetScopeAccessor = null,
    ILicensingCapabilityService? licensingCapabilityService = null,
    Func<bool>? budgetExhaustedSignal = null)
{
    /// <summary>
    ///     How many files this review may work on at once. Reviewing several files in parallel is a licensed
    ///     capability, so without it a review works one file at a time however high the configured concurrency
    ///     is. It is the same rule the worker applies to whole jobs, one level down. A host with no licensing
    ///     service at all, such as the offline harness, keeps the configured value.
    /// </summary>
    private async Task<int> ResolveFileReviewConcurrencyAsync(CancellationToken ct)
    {
        var parallelReviewExecutionEnabled = licensingCapabilityService is null
                                             || await licensingCapabilityService.IsEnabledAsync(
                                                 PremiumCapabilityKey.ParallelReviewExecution,
                                                 ct);

        return ReviewConcurrencyPolicy.Effective(options.MaxFileReviewConcurrency, parallelReviewExecutionEnabled);
    }

    public async Task<FileReviewDispatchResult> ExecuteAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        IChatClient effectiveClient,
        CancellationToken ct)
    {
        var executionContext = baseContext;
        var jobWithResults = await jobRepository.GetByIdWithFileResultsAsync(job.Id, ct) ?? job;

        var existingResults = jobWithResults.FileReviewResults.ToDictionary(r => r.FilePath);

        // Some SCM providers (notably Azure DevOps) can return the same path more than once for a
        // single iteration when a file was touched in multiple commits within the iteration, after
        // a force-push that creates a new iteration over the same set of files, or for renamed
        // files that share both old and new paths. Treat the changed-files manifest as a set so the
        // file-index dictionary and downstream lookups do not throw on duplicate keys (which would
        // make the review retry loop unrecoverable).
        var allChangedFiles = DedupeChangedFiles(pr.ChangedFiles, job.Id, logger);
        var manifest = new ModelReviewManifest
        {
            JobId = job.Id, Attempt = job.RetryCount + 1,
            LeaseGeneration = baseContext.CapturedLeaseGeneration ?? (job.LeaseGeneration > 0 ? job.LeaseGeneration : null),
            ProviderScope = baseContext.ProviderScope ?? string.Empty,
            SourceConnectionId = baseContext.SourceConnectionId,
            Files = allChangedFiles.Take(10_000).Select(file => file.Path).ToArray(),
            InventoryComplete = allChangedFiles.Count <= 10_000, CapturedAt = DateTimeOffset.UtcNow,
        };
        if (!manifest.IsBounded)
        {
            manifest = manifest with { Files = [], InventoryComplete = false, UnavailableReason = "model-proof-limit-exceeded" };
        }

        job.RecordModelEvidenceManifest(manifest);
        try
        {
            await jobRepository.RecordModelManifestAsync(job.Id, job.RetryCount + 1, manifest, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Model inventory retention unavailable for job {JobId}: {FailureType}", job.Id, exception.GetType().Name);
        }

        var selection = ReviewFileSelectionService.SelectFilesForReview(
            allChangedFiles,
            existingResults,
            executionContext.ExclusionRules,
            ReviewPassSignature.ForPasses(executionContext.ReviewPasses));
        var filesToReview = selection.FilesToReview.ToList();

        foreach (var excludedFile in selection.ExcludedFiles)
        {
            var exclusionReason = executionContext.ExclusionRules.GetMatchingPattern(excludedFile.Path) ?? "excluded";
            logger.LogInformation(
                "Excluded file {FilePath} due to rule {Pattern} in job {JobId}",
                excludedFile.Path,
                exclusionReason,
                job.Id);
            var existingExcluded = existingResults.GetValueOrDefault(excludedFile.Path);
            await this.MarkFileExcludedAsync(job, excludedFile, executionContext, existingExcluded, exclusionReason, ct);
        }

        // A file that the pull request only moves or renames has no changed line, so ProPR does not review it.
        // The file is recorded like an excluded file, with the move as the reason, and appears in the job protocol
        // beside the reviewed files.
        foreach (var movedFile in selection.UnchangedMoveFiles)
        {
            logger.LogInformation(
                "Skipped file {FilePath} in job {JobId}: moved from {OriginalPath} without content changes",
                movedFile.Path,
                job.Id,
                movedFile.OriginalPath);
            var existingMoved = existingResults.GetValueOrDefault(movedFile.Path);
            await this.MarkFileExcludedAsync(
                job,
                movedFile,
                executionContext,
                existingMoved,
                ReviewFileSelectionService.DescribeUnchangedMove(movedFile),
                ct);
        }

        // Fix the "files reviewed" progress denominator: deduped in-scope changed files after exclusions and
        // unchanged moves for this iteration. Derived from the frozen changed set and the exclusion rules — NOT
        // from selection.ExcludedFiles, which drops already-complete excluded rows on a retry and would inflate
        // the denominator. Computing it from the rules keeps it stable across re-dispatch. Persisted before
        // the zero-files early return below so the denominator exists even when nothing needs review. The
        // number of unchanged moves is derived the same way, because ProPR writes it into the summary on every
        // attempt.
        var exclusionRules = executionContext.ExclusionRules;
        var notExcludedFiles = allChangedFiles.Where(f => !exclusionRules.Matches(f.Path)).ToList();
        var unchangedMoveFileCount = notExcludedFiles.Count(ReviewFileSelectionService.IsUnchangedMove);
        var inScopeChangedFileCount = notExcludedFiles.Count - unchangedMoveFileCount;
        await jobRepository.UpdateInScopeChangedFileCountAsync(job.Id, inScopeChangedFileCount, ct);

        filesToReview =
        [
            .. filesToReview
                .OrderBy(f => f.IsBinary || f.ChangeType == ChangeType.Delete ? 1 : 0)
                .ThenByDescending(f => (f.FullContent?.Length ?? 0) + (f.UnifiedDiff?.Length ?? 0))
                .ThenBy(f => f.Path),
        ];

        var exceptions = new List<Exception>();
        var failedReviewFilePaths = new List<string>();
        var budgetSoftCapSkippedFiles = new List<string>();
        if (filesToReview.Count == 0)
        {
            return new FileReviewDispatchResult(existingResults, exceptions, failedReviewFilePaths, BudgetSoftCapSummary.None, unchangedMoveFileCount);
        }

        using var semaphore = new SemaphoreSlim(await this.ResolveFileReviewConcurrencyAsync(ct));
        var fileIndexByPath = allChangedFiles
            .Select((f, i) => (f.Path, Index: i + 1))
            .ToDictionary(x => x.Path, x => x.Index);
        var totalChangedFileCount = allChangedFiles.Count;
        var groups = executionContext.GroupFileReviews && filesToReview.Count > 1 && !DispatchStopped()
            ? await fileReviewer.PlanGroupsAsync(pr, filesToReview, executionContext, ct, DispatchStopped)
            : [];
        if (groups.Count == 0)
        {
            groups = filesToReview.Select(file => new FileReviewGroup([file], 0)).ToArray();
        }

        var dispatchOrder = filesToReview.Select((file, index) => (file.Path, index)).ToDictionary(item => item.Path, item => item.index);

        bool BudgetReached() =>
            budgetScopeAccessor?.Current?.IsIncrementSoftCapReached() == true || budgetExhaustedSignal?.Invoke() == true;

        bool DispatchStopped() => BudgetReached() || executionContext.TimeLimit?.IsReached() == true;

        async Task<bool> CanStartAsync(IReadOnlyList<ChangedFile> files)
        {
            // In-flight work finishes. The budget and the tenant deadline stop the next dispatch.
            if (BudgetReached())
            {
                lock (budgetSoftCapSkippedFiles)
                {
                    budgetSoftCapSkippedFiles.AddRange(files.Select(file => file.Path));
                }

                foreach (var file in files)
                {
                    logger.LogInformation(
                        "Skipped file {FilePath} in job {JobId}: per-increment budget soft cap reached",
                        file.Path, job.Id);
                    await RecordSkippedOpportunityAsync(file);
                }

                return false;
            }

            var timeLimit = executionContext.TimeLimit;
            if (timeLimit is null || !timeLimit.IsReached())
            {
                return true;
            }

            foreach (var file in files)
            {
                timeLimit.RecordSkippedFile(file.Path);
                logger.LogInformation(
                    "Skipped file {FilePath} in job {JobId}: the tenant's maximum review duration of {MaxReviewDurationSeconds} seconds was reached",
                    file.Path, job.Id, timeLimit.MaxReviewDurationSeconds);
                await RecordSkippedOpportunityAsync(file);
            }

            return false;
        }

        void RecordFailure(string path, Exception ex)
        {
            logger.LogWarning(ex, "Failed review for file {FilePath} in job {JobId}", path, job.Id);
            lock (exceptions)
            {
                exceptions.Add(ex);
                failedReviewFilePaths.Add(path);
            }
        }

        async Task ReviewSingleAsync(ChangedFile file, ReviewFileResult? checkpoint)
        {
            try
            {
                await fileReviewer.ReviewAsync(
                    job, pr, file, fileIndexByPath[file.Path], totalChangedFileCount, executionContext, checkpoint, effectiveClient, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordFailure(file.Path, ex);
            }
        }

        async Task<FileReviewer.GroupReviewAttempt?> RunUnitAsync(FileReviewGroup group, string? label, ReviewFileResult? fallbackCheckpoint)
        {
            try
            {
                if (!await CanStartAsync(group.Files))
                {
                    return null;
                }

                if (label is null)
                {
                    var file = group.Files[0];
                    await ReviewSingleAsync(file, fallbackCheckpoint ?? existingResults.GetValueOrDefault(file.Path));
                    return null;
                }

                var attempt = await fileReviewer.ReviewGroupAsync(
                    job, pr, group, label, fileIndexByPath, existingResults, executionContext, effectiveClient, ct, DispatchStopped);
                foreach (var failure in attempt.Failures)
                {
                    RecordFailure(failure.Path, failure.Error);
                }

                return attempt;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var file in group.Files)
                {
                    RecordFailure(file.Path, ex);
                }

                return null;
            }
        }

        // Records the model opportunity of a file the scan did not start, so the analytics count it as skipped.
        async Task RecordSkippedOpportunityAsync(ChangedFile file)
        {
            var skippedContext = executionContext.CloneForPass();
            skippedContext.ModelEvidenceScope = ModelReviewCapture.Scope(job, file, skippedContext);
            var skippedProof = skippedContext.ModelEvidenceScope with
            {
                InventoryComplete = false,
                Passes = [ModelReviewCapture.Pass(skippedContext, 1, DateTimeOffset.UtcNow, ModelGenerationDisposition.Skipped, [])],
            };
            // An analytics-only skip must not create an incomplete ordinary review checkpoint.
            try
            {
                await jobRepository.RecordModelManifestAsync(
                    job.Id, job.RetryCount + 1,
                    manifest with { PullRequestPasses = [skippedProof] }, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Skipped model opportunity retention unavailable for job {JobId}: {FailureType}", job.Id, exception.GetType().Name);
            }
        }

        var tasks = new List<Task>(groups.Count);
        var groupNumber = 0;
        foreach (var group in groups.OrderBy(group => group.Files.Min(file => dispatchOrder[file.Path])))
        {
            var label = group.Files.Count > 1 ? $"Group {++groupNumber}" : null;
            tasks.Add(ReviewUnitAsync(group, label));
        }

        await Task.WhenAll(tasks);
        return new FileReviewDispatchResult(
            existingResults,
            exceptions,
            failedReviewFilePaths,
            BuildBudgetSoftCapSummary(budgetSoftCapSkippedFiles),
            unchangedMoveFileCount);

        async Task ReviewUnitAsync(FileReviewGroup group, string? label, ReviewFileResult? fallbackCheckpoint = null)
        {
            FileReviewer.GroupReviewAttempt? attempt;
            await semaphore.WaitAsync(ct);
            try
            {
                attempt = await RunUnitAsync(group, label, fallbackCheckpoint);
            }
            finally
            {
                semaphore.Release();
            }

            if (attempt?.SplitGroups is { } split)
            {
                var subgroupNumber = 0;
                await Task.WhenAll(
                    split.Select(subgroup =>
                        ReviewUnitAsync(subgroup, subgroup.Files.Count > 1 ? $"{label}.{++subgroupNumber}" : null)));
            }

            if (attempt?.FallbackCheckpoints is { } checkpoints)
            {
                await Task.WhenAll(
                    group.Files.Select(file =>
                        ReviewUnitAsync(new FileReviewGroup([file], 0), null, checkpoints.GetValueOrDefault(file.Path))));
            }
        }
    }

    // Maps the ambient scope's recorded increment soft-cap breach (if any) plus the files this run consequently
    // skipped into a provider-neutral summary. Threshold/spend are read from the breach recorded when the cap was
    // first observed; the skipped set is non-empty exactly when the cap tripped.
    private BudgetSoftCapSummary BuildBudgetSoftCapSummary(IReadOnlyList<string> skippedFiles)
    {
        var breach = budgetScopeAccessor?.Current?.IncrementSoftCapBreach;
        if (breach is not null)
        {
            return new BudgetSoftCapSummary(true, breach.ThresholdUsd, breach.SpentUsd, skippedFiles);
        }

        // The signal carries the verdict without the figures: the cap and the spend are metered where the
        // completions are priced, and a summary with the bit set and no numbers is honest about that.
        if (budgetExhaustedSignal?.Invoke() == true)
        {
            return new BudgetSoftCapSummary(true, null, null, skippedFiles);
        }

        return BudgetSoftCapSummary.None;
    }

    // Records a file that ProPR does not review as excluded, with the reason that appears in the job protocol.
    private async Task MarkFileExcludedAsync(
        ReviewJob job,
        ChangedFile file,
        ReviewSystemContext context,
        ReviewFileResult? existingResult,
        string exclusionReason,
        CancellationToken ct)
    {
        // The job holds one result per file. A result that already exists is reused, also a completed one: a file
        // reviewed under an earlier pass configuration is selected again and can now be excluded or count as an
        // unchanged move, and a second row for the same path would break the next dispatch.
        ReviewFileResult fileResult;
        if (existingResult is not null)
        {
            existingResult.ResetForRetry();
            existingResult.RecordModelEvidence(ModelReviewCapture.Scope(job, file, context));
            existingResult.MarkExcluded(exclusionReason);
            await jobRepository.UpdateFileResultAsync(existingResult, ct);
            fileResult = existingResult;
        }
        else
        {
            fileResult = new ReviewFileResult(job.Id, file.Path);
            fileResult.RecordModelEvidence(ModelReviewCapture.Scope(job, file, context));
            fileResult.MarkExcluded(exclusionReason);
            await jobRepository.AddFileResultAsync(fileResult, ct);
        }

        Guid? protocolId = null;
        try
        {
            protocolId = await protocolRecorder.BeginAsync(
                job.Id,
                job.RetryCount + 1,
                file.Path,
                fileResult.Id,
                ct: ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to begin protocol for file {FilePath} in job {JobId}", file.Path, job.Id);
        }

        if (protocolId.HasValue)
        {
            await protocolRecorder.SetCompletedAsync(protocolId.Value, "Excluded", 0, 0, 0, 0, null, ct);
        }
    }

    private static IReadOnlyList<ChangedFile> DedupeChangedFiles(
        IReadOnlyList<ChangedFile> changedFiles,
        Guid jobId,
        ILogger logger)
    {
        if (changedFiles.Count < 2)
        {
            return changedFiles;
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = 0;
        var deduped = new List<ChangedFile>(changedFiles.Count);
        foreach (var file in changedFiles)
        {
            if (seenPaths.Add(file.Path))
            {
                deduped.Add(file);
            }
            else
            {
                duplicates++;
            }
        }

        if (duplicates > 0)
        {
            logger.LogWarning(
                "Dropped {DuplicateCount} duplicate changed-file path(s) from PR manifest for job {JobId}; review will continue with the first occurrence of each path",
                duplicates,
                jobId);
        }

        return deduped;
    }

    /// <summary>The outcome of one dispatch of the file reviews of a job.</summary>
    /// <param name="ExistingResults">The file results the job had when the dispatch started, by path.</param>
    /// <param name="Exceptions">The exceptions of the file reviews that failed.</param>
    /// <param name="FailedReviewFilePaths">The paths of the files whose review failed, in the order of <paramref name="Exceptions" />.</param>
    /// <param name="BudgetSoftCap">Whether the per-increment budget soft cap stopped the dispatch, and the files it left out.</param>
    /// <param name="UnchangedMoveFileCount">
    ///     How many files of the pull request were only moved or renamed and therefore not reviewed, counted over
    ///     the whole change set so that every attempt of the job reports the same number.
    /// </param>
    internal sealed record FileReviewDispatchResult(
        IReadOnlyDictionary<string, ReviewFileResult> ExistingResults,
        IReadOnlyList<Exception> Exceptions,
        IReadOnlyList<string> FailedReviewFilePaths,
        BudgetSoftCapSummary BudgetSoftCap,
        int UnchangedMoveFileCount);

    /// <summary>
    ///     Summary of a per-increment budget soft-cap stop within a review run: whether it tripped, the USD
    ///     threshold reached and the metered spend at that point, and the file paths that were consequently not
    ///     scanned. Provider-neutral so it can flow into the review summary without leaking budget types downstream.
    /// </summary>
    internal sealed record BudgetSoftCapSummary(
        bool SoftCapped,
        decimal? ThresholdUsd,
        decimal? SpentUsd,
        IReadOnlyList<string> SkippedFilePaths)
    {
        public static BudgetSoftCapSummary None { get; } = new(false, null, null, []);
    }
}
