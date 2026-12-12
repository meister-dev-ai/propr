// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;

internal sealed partial class FileReviewer
{
    internal Task<IReadOnlyList<FileReviewGroup>> PlanGroupsAsync(
        PullRequest pr, IReadOnlyList<ChangedFile> files, ReviewSystemContext context, CancellationToken ct, Func<bool> shouldStop)
    {
        return this.CreateGroupPlanner(context).PlanAsync(
            files,
            ReviewGroupPrompt.ComputeDiffBudget(pr, context, options),
            file => ReviewGroupPrompt.EstimateFileTokens(file, context.TokenizerName),
            ct,
            shouldStop: shouldStop);
    }

    private FileReviewGroupPlanner CreateGroupPlanner(ReviewSystemContext context)
    {
        return new FileReviewGroupPlanner(
            structuralAnalyzer,
            Math.Min(context.MaxStructuralParseBytes ?? options.MaxStructuralParseBytes, options.MaxStructuralParseBytes));
    }

    internal async Task<GroupReviewAttempt> ReviewGroupAsync(
        ReviewJob job,
        PullRequest pr,
        FileReviewGroup group,
        string label,
        IReadOnlyDictionary<string, int> fileIndices,
        IReadOnlyDictionary<string, ReviewFileResult> existingResults,
        ReviewSystemContext baseContext,
        IChatClient effectiveClient,
        CancellationToken ct,
        Func<bool> shouldStop)
    {
        var verdicts = new List<TriageVerdict>(group.Files.Count);
        try
        {
            foreach (var file in group.Files)
            {
                verdicts.Add(await this.ClassifyTierAsync(job, file, baseContext, ct));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Group triage could not complete for job {JobId}: {FailureType}", job.Id, ex.GetType().Name);
            return new GroupReviewAttempt([], new Dictionary<string, ReviewFileResult>());
        }

        // The group includes all members at the highest effort tier they require. Specialist passes still
        // use each member's triage and risk markers.
        var tier = verdicts.Max(verdict => verdict.Tier);
        var runtime = await this.ResolveTierRuntimeAsync(job, tier, ct);
        var profile = ResolvePipelineProfile(job, pipelineProfileProvider);
        var firstFile = group.Files[0];
        var groupContext = this.CreateBaselineContext(
            job, pr, firstFile, fileIndices[firstFile.Path], fileIndices.Count,
            baseContext, null, tier, runtime, effectiveClient, profile);
        groupContext.ReviewGroupLabel = label;
        groupContext.IncludeLinkedItemsInContext = baseContext.IncludeLinkedItemsInContext;
        groupContext.CaptureReasoning = baseContext.CaptureReasoning;
        var groupPr = pr with { ChangedFiles = group.Files, AllChangedFileSummaries = pr.AllPrFileSummaries };

        // The selected tier can use a smaller context window or a different tokenizer than the default.
        if (!ReviewGroupPrompt.CanFit(groupPr, groupContext, options))
        {
            var split = await this.CreateGroupPlanner(baseContext).PlanAsync(
                group.Files,
                ReviewGroupPrompt.ComputeDiffBudget(groupPr, groupContext, options),
                file => ReviewGroupPrompt.EstimateFileTokens(file, groupContext.TokenizerName),
                ct,
                files => ReviewGroupPrompt.CanFit(groupPr with { ChangedFiles = files }, groupContext, options),
                shouldStop);
            if (split.Count == 0)
            {
                split = group.Files.Select(file => new FileReviewGroup([file], 0)).ToArray();
            }

            return new GroupReviewAttempt([], SplitGroups: split);
        }

        var protocolId = await this.BeginBaselineProtocolAsync(job, label, null, tier, runtime, ct);
        groupContext.ActiveProtocolId = protocolId;
        groupContext.ProtocolRecorder = protocolId.HasValue ? protocolRecorder : null;
        var checkpoints = new Dictionary<string, ReviewFileResult>(StringComparer.Ordinal);
        var prepared = new List<PreparedBaselineFile>(group.Files.Count);
        var failures = new List<FileReviewFailure>();
        var status = "Failed";
        var generationStartedAt = DateTimeOffset.UtcNow;
        var generationStarted = false;
        var generationReturned = false;
        var groupRecorded = false;

        async Task RecordGroupAsync(Guid id, CancellationToken token)
        {
            var metadata = JsonSerializer.Serialize(
                new
                {
                    label,
                    filePaths = group.Files.Select(file => file.Path).ToArray(),
                    leaseGeneration = baseContext.CapturedLeaseGeneration ?? (job.LeaseGeneration > 0 ? job.LeaseGeneration : null),
                    estimatedInputTokens = ReviewGroupPrompt.EstimateInputTokens(groupPr, groupContext),
                    inputTokenBudget = ReviewGroupPrompt.ResolveInputBudget(groupContext, ToolAwareAiReviewCore.ResolveMaxOutputTokens(options, tier)),
                });
            await protocolRecorder.RecordReviewStrategyEventAsync(id, ReviewProtocolEventNames.ReviewGroupStarted, null, metadata, null, token);
            groupRecorded = true;
        }

        try
        {
            foreach (var (file, verdict) in group.Files.Zip(verdicts))
            {
                var checkpoint = await this.InitializeFileResultAsync(job, file, existingResults.GetValueOrDefault(file.Path), ct);
                checkpoints.Add(file.Path, checkpoint);
                var index = fileIndices[file.Path];
                var fileContext = this.CreateBaselineContext(
                    job, pr, file, index, fileIndices.Count, baseContext, protocolId, verdict.Tier, runtime, effectiveClient, profile);
                prepared.Add(
                    await this.PrepareBaselineFileAsync(
                        job, pr, file, index, fileIndices.Count, checkpoint, fileContext, verdict, profile, ct, recordFocusedGuidance: false));
            }

            var memberHints = prepared.Select(member => member.Context.PerFileHint).OfType<PerFileReviewHint>().ToArray();
            groupContext.ReviewGroupGuidance = ReviewPrompts.BuildGroupGuidance(memberHints);
            if (!string.IsNullOrEmpty(groupContext.ReviewGroupGuidance))
            {
                if (!ReviewGroupPrompt.CanFit(groupPr, groupContext, options))
                {
                    groupContext.ReviewGroupGuidance =
                        ReviewPrompts.BuildGroupGuidance(memberHints.Select(hint => hint with { PrefetchedContextEvidence = [] }));
                    if (!ReviewGroupPrompt.CanFit(groupPr, groupContext, options))
                    {
                        status = "Skipped";
                        return new GroupReviewAttempt([], checkpoints);
                    }
                }

                if (!string.IsNullOrEmpty(groupContext.ReviewGroupGuidance))
                {
                    foreach (var member in prepared)
                    {
                        await RecordFocusedGuidanceUsageAsync(protocolRecorder, protocolId, member.File.Path, member.Context, "group_review", ct);
                    }
                }
            }

            if (protocolId is { } id)
            {
                await RecordGroupAsync(id, ct);
            }

            generationStartedAt = DateTimeOffset.UtcNow;
            foreach (var member in prepared)
            {
                await this.CheckpointGenerationAsync(
                    job, member.File, member.Context, 1, generationStartedAt, ModelGenerationDisposition.Unknown, [], false, ct);
            }

            generationStarted = true;
            var paths = new ReviewGroupFindingPaths(group.Files, groupPr.AllPrFileSummaries);
            var result = paths.Validate(await this.ReviewFileCoreAsync(groupPr, groupContext, ct));
            generationReturned = true;
            var memberResults = new List<ReviewResult>(prepared.Count);
            foreach (var member in prepared)
            {
                var memberResult = ProjectGroupResult(result, member.File);
                memberResults.Add(memberResult);
                await this.RecordBaselineGenerationAsync(job, member, memberResult, generationStartedAt, ct);
            }

            if (groupContext.ContextBudgetOutcome == ReviewContextBudgetOutcome.Skipped)
            {
                status = "Skipped";
                return new GroupReviewAttempt([], checkpoints);
            }

            if (result.GenerationDisposition == ModelGenerationDisposition.InvalidOutput)
            {
                logger.LogWarning("Grouped review for job {JobId} returned an unusable answer. Reviewing files individually.", job.Id);
                return new GroupReviewAttempt([], checkpoints);
            }

            var pendingSummary = result.Summary;
            foreach (var (member, memberResult) in prepared.Zip(memberResults))
            {
                member.Context.LoopMetrics = groupContext.LoopMetrics;
                member.Context.ReviewerFileReads = groupContext.ReviewerFileReads;
                try
                {
                    await this.FinishBaselineFileAsync(job, pr, member, runtime, effectiveClient, memberResult with { Summary = pendingSummary }, null, ct);
                    pendingSummary = string.Empty;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (!member.Checkpoint.IsComplete)
                    {
                        await this.FailReviewAsync(member.Checkpoint, member.Context, null, ex, ct);
                    }

                    failures.Add(new FileReviewFailure(member.File.Path, ex));
                }
            }

            if (failures.Count == 0)
            {
                status = "Completed";
            }
            else if (failures.Count < prepared.Count)
            {
                status = "Partial";
            }

            return new GroupReviewAttempt(failures);
        }
        catch (OperationCanceledException)
        {
            if (!generationReturned)
            {
                foreach (var member in prepared)
                {
                    await this.CheckpointGenerationAsync(
                        job, member.File, member.Context, 1, generationStartedAt, ModelGenerationDisposition.Cancelled, [], false, CancellationToken.None);
                }
            }

            if (prepared.Any(member => member.Checkpoint.IsComplete))
            {
                status = "Partial";
            }

            throw;
        }
        catch (Exception ex)
        {
            if (!generationStarted)
            {
                logger.LogWarning("Group preparation could not complete for job {JobId}: {FailureType}", job.Id, ex.GetType().Name);
                return new GroupReviewAttempt([], checkpoints);
            }

            if (!generationReturned)
            {
                foreach (var member in prepared)
                {
                    await this.CheckpointGenerationAsync(
                        job, member.File, member.Context, 1, generationStartedAt, ModelGenerationDisposition.Failed, [], false, ct);
                }
            }

            foreach (var checkpoint in checkpoints.Values.Where(checkpoint => !checkpoint.IsComplete && !checkpoint.IsFailed))
            {
                await this.FailReviewAsync(checkpoint, null, null, ex, ct);
            }

            return new GroupReviewAttempt(
                group.Files
                    .Where(file => checkpoints.GetValueOrDefault(file.Path)?.IsComplete != true)
                    .Select(file => new FileReviewFailure(file.Path, ex))
                    .ToArray());
        }
        finally
        {
            if (protocolId is { } id)
            {
                try
                {
                    var completionToken = ct.IsCancellationRequested ? CancellationToken.None : ct;
                    if (!groupRecorded)
                    {
                        await RecordGroupAsync(id, completionToken);
                    }

                    var metrics = groupContext.LoopMetrics;
                    await protocolRecorder.SetCompletedAsync(
                        id, status, metrics?.TotalInputTokens ?? 0, metrics?.TotalOutputTokens ?? 0,
                        metrics?.Iterations ?? 0, metrics?.ToolCallCount ?? 0, metrics?.FinalConfidence,
                        completionToken, metrics?.TotalCachedInputTokens,
                        metrics?.ObservedCacheUsageDetails == true ? CacheObservabilityStatus.Observable : CacheObservabilityStatus.Unobservable,
                        metrics?.TotalCacheWriteTokens, metrics?.TotalReasoningTokens);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Group protocol {ProtocolId} could not be completed: {FailureType}", id, ex.GetType().Name);
                }
            }
        }
    }

    private static ReviewResult ProjectGroupResult(ReviewResult result, ChangedFile file)
    {
        bool IsForFile(ReviewComment comment) => string.Equals(comment.FilePath, file.Path, StringComparison.Ordinal);

        return result with
        {
            Summary = string.Empty,
            Comments = result.Comments.Where(IsForFile).ToArray(),
            WithheldFindings = result.WithheldFindings.Where(finding => IsForFile(finding.Comment)).ToArray(),
        };
    }

    internal sealed record FileReviewFailure(string Path, Exception Error);

    internal sealed record GroupReviewAttempt(
        IReadOnlyList<FileReviewFailure> Failures,
        IReadOnlyDictionary<string, ReviewFileResult>? FallbackCheckpoints = null,
        IReadOnlyList<FileReviewGroup>? SplitGroups = null);
}
