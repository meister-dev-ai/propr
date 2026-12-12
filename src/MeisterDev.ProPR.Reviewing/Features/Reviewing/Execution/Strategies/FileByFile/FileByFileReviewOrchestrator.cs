// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Deduplication;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.ReviewFindingGate;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using MeisterDev.ProPR.ProRV.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;

internal sealed partial class FileByFileReviewOrchestrator(
    IProtocolRecorder protocolRecorder,
    IReviewFileResultStore jobRepository,
    IChatClient? chatClient,
    IOptions<AiReviewOptions> options,
    ILogger<FileByFileReviewOrchestrator> logger,
    FileReviewer fileReviewer,
    FileReviewDispatchPlanner? fileReviewDispatchPlanner = null,
    ReviewSynthesisExecutor? reviewSynthesisExecutor = null,
    CandidateFindingFactory? candidateFindingFactory = null,
    QualityFilterExecutor? qualityFilterExecutor = null,
    PrLevelReviewVerificationExecutor? prLevelReviewVerificationExecutor = null,
    IAiRuntimeResolver? aiRuntimeResolver = null,
    IDeterministicReviewFindingGate? deterministicReviewFindingGate = null,
    IEnumerable<IReviewInvariantFactProvider>? reviewInvariantFactProviders = null,
    IReviewClaimExtractor? reviewClaimExtractor = null,
    ISummaryReconciliationService? summaryReconciliationService = null,
    Func<IPrWideCandidateGenerator?>? prWideCandidateGeneratorFactory = null,
    ILogicalModelResolver? logicalModelResolver = null) : IFileByFileReviewOrchestrator
{
    private readonly AiReviewOptions _opts = options.Value;

    public FileByFileReviewOrchestrator(
        IAiReviewCore aiCore,
        IProtocolRecorder protocolRecorder,
        IReviewFileResultStore jobRepository,
        IChatClient? chatClient,
        IOptions<AiReviewOptions> options,
        ILogger<FileByFileReviewOrchestrator> logger,
        IThreadMemoryService? memoryService = null,
        IAiRuntimeResolver? aiRuntimeResolver = null,
        CommentRelevanceFilterRegistry? commentRelevanceFilterRegistry = null,
        IDeterministicReviewFindingGate? deterministicReviewFindingGate = null,
        IEnumerable<IReviewInvariantFactProvider>? reviewInvariantFactProviders = null,
        IReviewClaimExtractor? reviewClaimExtractor = null,
        IReviewFindingVerifier? reviewFindingVerifier = null,
        IReviewEvidenceCollector? reviewEvidenceCollector = null,
        ISummaryReconciliationService? summaryReconciliationService = null,
        IReviewPipeline<PerFileReviewContext>? perFilePipeline = null,
        IReviewPipelineProfileProvider? pipelineProfileProvider = null,
        IProRVPrefilter? proRvPrefilter = null,
        Func<IPrWideCandidateGenerator?>? prWideCandidateGeneratorFactory = null,
        ILogicalModelResolver? logicalModelResolver = null,
        IStructuralCodeAnalyzer? structuralAnalyzer = null)
        : this(
            protocolRecorder,
            jobRepository,
            chatClient,
            options,
            logger,
            new FileReviewer(
                null,
                aiCore,
                protocolRecorder,
                jobRepository,
                options.Value,
                logger,
                perFilePipeline ?? CreateDefaultPerFilePipeline(
                    options.Value,
                    protocolRecorder,
                    proRvPrefilter,
                    aiRuntimeResolver),
                memoryService,
                aiRuntimeResolver,
                new CommentRelevanceFilterExecutor(commentRelevanceFilterRegistry, protocolRecorder),
                reviewInvariantFactProviders,
                new LocalReviewVerificationExecutor(reviewClaimExtractor, reviewFindingVerifier, protocolRecorder),
                pipelineProfileProvider,
                proRvPrefilter,
                logicalModelResolver: logicalModelResolver,
                structuralAnalyzer: structuralAnalyzer),
            null,
            null,
            null,
            null,
            new PrLevelReviewVerificationExecutor(
                reviewClaimExtractor,
                reviewEvidenceCollector,
                protocolRecorder,
                options.Value,
                reviewFindingVerifier,
                reviewInvariantFactProviders),
            aiRuntimeResolver,
            deterministicReviewFindingGate,
            reviewInvariantFactProviders,
            reviewClaimExtractor,
            summaryReconciliationService,
            prWideCandidateGeneratorFactory,
            logicalModelResolver)
    {
    }

    public async Task<ReviewResult> ReviewAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        CancellationToken ct,
        IChatClient? overrideClient = null)
    {
        var effectiveClient = overrideClient ?? chatClient
            ?? throw new InvalidOperationException("No chat client available for file review orchestration.");
        await this.RecordReviewProfileSelectedEventAsync(job, baseContext, ct);
        var dispatchResult = await this.GetDispatchPlanner().ExecuteAsync(job, pr, baseContext, effectiveClient, ct);
        var budgetSoftCap = dispatchResult.BudgetSoftCap;

        // When no file was reviewed, there is nothing to synthesize. A synthesis over no file still writes a summary
        // that states that no findings remained, and a reader takes it for a review that found nothing. The attempt
        // therefore ends here, without the pull-request-wide passes and without a synthesis, and the exception
        // carries the files whose review failed.
        int? reviewedFileCount = null;
        if (dispatchResult.Exceptions.Count > 0)
        {
            reviewedFileCount = await this.CountReviewedFilesAsync(job, ct);
            if (reviewedFileCount == 0)
            {
                LogNoFileReviewed(logger, job.Id, dispatchResult.Exceptions.Count);
                throw new PartialReviewFailureException(
                    dispatchResult.Exceptions.Count,
                    pr.ChangedFiles.Count,
                    dispatchResult.Exceptions,
                    null,
                    dispatchResult.FailedReviewFilePaths,
                    reviewedFileCount);
            }
        }

        // Job-level PR-wide-scope pass entries run once over the whole change set here — after the per-file fan-out
        // and before synthesis — and their candidates are threaded into synthesis so they flow through the shared
        // verify -> gate -> publish path alongside the synthesized cross-cutting findings. When the per-increment
        // soft cap has tripped, this is further scanning work, so it is skipped along with the remaining files and
        // the job goes straight to synthesis of what was reviewed. The passes check the tenant's maximum review
        // duration themselves, before each entry.
        IReadOnlyList<CandidateReviewFinding> prWideCandidates = budgetSoftCap.SoftCapped
            ? []
            : await this.RunPrWideScopePassesAsync(job, pr, baseContext, ct);

        if (dispatchResult.Exceptions.Count > 0)
        {
            // Attempt synthesis for the files that did succeed before propagating the partial failure.
            // This ensures that results from successfully-reviewed files are available (e.g. for posting
            // on the final retry) even when some files could not be reviewed. The result carries the files whose
            // review failed, and ProPR lists them in the published summary.
            ReviewResult? partialResult = null;
            try
            {
                var synthesized = await this.SynthesizeResultsAsync(
                    job, pr, baseContext, effectiveClient, prWideCandidates, budgetSoftCap, dispatchResult.UnchangedMoveFileCount, ct);
                partialResult = synthesized with { FailedReviewFilePaths = dispatchResult.FailedReviewFilePaths };
            }
            catch (Exception ex)
            {
                LogSynthesisFailed(logger, job.Id, ex);
            }

            throw new PartialReviewFailureException(
                dispatchResult.Exceptions.Count,
                pr.ChangedFiles.Count,
                dispatchResult.Exceptions,
                partialResult,
                dispatchResult.FailedReviewFilePaths,
                reviewedFileCount);
        }

        return await this.SynthesizeResultsAsync(
            job, pr, baseContext, effectiveClient, prWideCandidates, budgetSoftCap, dispatchResult.UnchangedMoveFileCount, ct);
    }

    // Runs each pr_wide-scope entry in the client's review-pass list once at the job level. Each entry resolves to
    // its own configured model via the by-model seam (the same seam per-file passes use); an entry whose model
    // cannot be resolved is skipped with a trace and never falls back to another connection, while the remaining
    // entries still run. Returns the collected candidates, which the caller threads into synthesis. Returns an empty
    // list when there is no generator, no resolver, or no pr_wide entry — leaving a review without one byte-identical.
    private async Task<IReadOnlyList<CandidateReviewFinding>> RunPrWideScopePassesAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        CancellationToken ct)
    {
        var prWidePasses = baseContext.ReviewPasses
            .Select((pass, ordinal) => (pass, ordinal))
            .Where(entry => string.Equals(entry.pass.Scope, ReviewPassScope.PrWide, StringComparison.Ordinal))
            .ToList();
        if (prWidePasses.Count == 0)
        {
            return [];
        }

        // The factory-null case goes through the same log as a factory that answers null: a pass list
        // carrying pr_wide entries a composition cannot run is a skip worth a line, wherever the null is.
        var generator = prWideCandidateGeneratorFactory?.Invoke();
        if (generator is null || aiRuntimeResolver is null)
        {
            LogPrWideScopeUnavailable(logger, job.Id, generator is null, aiRuntimeResolver is null);
            return [];
        }

        var budget = new PrWideGenerationBudget(
            MaxInvestigations: 3,
            MaxToolCallsPerInvestigation: 3,
            MaxSeedFilesPerInvestigation: 5);

        var collected = new List<CandidateReviewFinding>();
        for (var index = 0; index < prWidePasses.Count; index++)
        {
            var (pass, ordinal) = prWidePasses[index];

            // Each entry is further scanning work, so none starts once the tenant's maximum review duration has
            // passed. Candidates an earlier entry produced still go to synthesis. Only a skipped publishing entry
            // is recorded, because a shadow entry contributes nothing the summary would miss.
            if (baseContext.TimeLimit is { } timeLimit && timeLimit.IsReached())
            {
                if (prWidePasses.Skip(index).Any(entry => !entry.pass.Shadow))
                {
                    timeLimit.RecordSkippedPrWidePasses();
                }

                LogPrWideScopePassesSkippedAtTimeLimit(logger, job.Id, timeLimit.MaxReviewDurationSeconds);
                break;
            }

            IResolvedAiChatRuntime runtime;
            string? level;
            try
            {
                // A pass that names a logical model resolves through the catalog; legacy passes bind a concrete model. A
                // pass runs at its own level, then at the level of its logical model, then at the model's default level.
                if (!string.IsNullOrEmpty(pass.LogicalModelName) && logicalModelResolver is not null)
                {
                    var resolvedRole = await logicalModelResolver.ResolveChatRuntimeAsync(job.ClientId, pass.LogicalModelName, ct: ct);
                    runtime = resolvedRole.Runtime;
                    level = ReasoningLevelSelection.FirstSet(pass.ReasoningLevel, resolvedRole.ReasoningLevel, runtime.Model.DefaultReasoningLevel);
                }
                else
                {
                    runtime = await aiRuntimeResolver.ResolveChatRuntimeForModelAsync(job.ClientId, pass.ConfiguredModelId, ct);
                    level = ReasoningLevelSelection.FirstSet(pass.ReasoningLevel, runtime.Model.DefaultReasoningLevel);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Never fall back to another connection: skip this entry with a trace and let the rest run.
                LogPrWideScopePassModelUnresolved(logger, job.Id, pass.ConfiguredModelId, ordinal, ex);
                continue;
            }

            // The per-file baseline is pass 1, so a job-level entry numbers as its list ordinal plus two.
            var candidates = await generator.GenerateCandidatesAsync(job, pr, baseContext, runtime, budget, ordinal + 2, pass.Shadow, level, ct);

            // A shadow entry still runs and records its full generation trace plus a shadow-completed event (both
            // inside the generator), but its candidates are never threaded into synthesis, so it never publishes.
            if (!pass.Shadow)
            {
                collected.AddRange(candidates);
            }
        }

        return collected;
    }

    private static IReviewPipeline<PerFileReviewContext> CreateDefaultPerFilePipeline(
        AiReviewOptions options,
        IProtocolRecorder protocolRecorder,
        IProRVPrefilter? proRvPrefilter,
        IAiRuntimeResolver? aiRuntimeResolver)
    {
        return new ReviewPipelineRunner<PerFileReviewContext>(
        [
            new FileByFileContextPrefetchStage(options, protocolRecorder),
            new FileByFileRiskMarkerStage(),
            new FileByFileConfidenceFloorStage(options, protocolRecorder),
            new FileByFileInfoCommentStripStage(protocolRecorder),
        ]);
    }

    private async Task<ReviewResult> SynthesizeResultsAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        IChatClient effectiveClient,
        IReadOnlyList<CandidateReviewFinding> prWideCandidates,
        FileReviewDispatchPlanner.BudgetSoftCapSummary budgetSoftCap,
        int unchangedMoveFileCount,
        CancellationToken ct)
    {
        // The quality filter runs only on findings that the evidence judge did not decide.
        var fileFindingsJudged = fileReviewer.VerifiesFindings && !baseContext.SkippedSteps.Contains(FileByFileReviewStepIds.LocalVerification);
        var result = await this.GetSynthesisExecutor()
            .SynthesizeAsync(job, pr, baseContext, effectiveClient, prWideCandidates, budgetSoftCap, ct, fileFindingsJudged);

        // A scan the tenant's maximum review duration cut short carries the files and passes it left out, so the
        // summary can name them and the job can record why it ended early.
        result = baseContext.TimeLimit?.ApplyTo(result) ?? result;
        return AppendCoverageNotes(result, unchangedMoveFileCount);
    }

    /// <summary>
    ///     Appends to the summary text the notes on files the review did not cover: the files that the pull request
    ///     only moves or renames, and the files that were not reviewed because the tenant's maximum review duration
    ///     was reached. The notes are part of the summary text, so the summary that ProPR stores with the job and
    ///     the summary that it posts on the pull request contain them both.
    /// </summary>
    private static ReviewResult AppendCoverageNotes(ReviewResult result, int unchangedMoveFileCount)
    {
        var notes = new List<string>(2);
        if (unchangedMoveFileCount > 0)
        {
            notes.Add(ContextBudgetSummarySections.FormatUnchangedMovesNote(unchangedMoveFileCount));
        }

        if (result.TimeLimitReached)
        {
            notes.Add(ContextBudgetSummarySections.FormatTimeLimitNote(result));
        }

        if (notes.Count == 0)
        {
            return result;
        }

        var summary = new StringBuilder(result.Summary.TrimEnd());
        foreach (var note in notes)
        {
            summary.AppendLine().AppendLine().Append(note);
        }

        return result with { Summary = summary.ToString() };
    }

    /// <summary>
    ///     Counts the files this job reviewed, in this attempt and in the attempts before it. A file counts when its
    ///     review completed for this job. An excluded file, a file skipped for the model context window and a file
    ///     carried forward from an earlier iteration do not count, because the synthesis reads no review of them.
    /// </summary>
    private async Task<int> CountReviewedFilesAsync(ReviewJob job, CancellationToken ct)
    {
        var jobWithResults = await jobRepository.GetByIdWithFileResultsAsync(job.Id, ct) ?? job;
        return jobWithResults.FileReviewResults.Count(result =>
            result.IsComplete
            && !result.IsExcluded
            && !result.IsCarriedForward
            && result.ContextBudgetOutcome != ReviewContextBudgetOutcome.Skipped);
    }

    private async Task RecordReviewProfileSelectedEventAsync(
        ReviewJob job,
        ReviewSystemContext baseContext,
        CancellationToken ct)
    {
        if (!baseContext.ActiveProtocolId.HasValue || baseContext.ProtocolRecorder is null)
        {
            return;
        }

        await baseContext.ProtocolRecorder.RecordReviewStrategyEventAsync(
            baseContext.ActiveProtocolId.Value,
            ReviewProtocolEventNames.ReviewProfileSelected,
            JsonSerializer.Serialize(
                new
                {
                    reviewKind = "file_by_file",
                }),
            JsonSerializer.Serialize(
                new
                {
                    profileId = job.ReviewPipelineProfileId ?? ReviewPipelineProfileCatalog.FileByFileBalancedProfileId,
                    isExplicit = !string.IsNullOrWhiteSpace(job.ReviewPipelineProfileId),
                }),
            null,
            ct);
    }

    internal static bool TryParseSynthesisResponse(
        string? responseText,
        out string summary,
        out IReadOnlyList<CandidateReviewFinding> crossCuttingComments)
    {
        return SynthesisResponseParser.TryParse(responseText, out summary, out crossCuttingComments, out _);
    }

    internal static string BuildPerFileFindingId(ReviewFileResult fileResult, int ordinal)
    {
        return $"finding-pf-{fileResult.Id:N}-{ordinal:D3}";
    }

    internal static string DetermineCategory(ReviewComment comment)
    {
        if (comment.Message.StartsWith("consider ", StringComparison.OrdinalIgnoreCase) ||
            comment.Message.Contains("you could also", StringComparison.OrdinalIgnoreCase) ||
            comment.Message.Contains("you might want to", StringComparison.OrdinalIgnoreCase))
        {
            return "non_actionable";
        }

        return CandidateReviewFinding.PerFileCommentCategory;
    }

    internal static ReviewComment CreateReviewComment(string? filePath, int? lineNumber, CommentSeverity severity, string message)
    {
        return new ReviewComment(filePath, NormalizeLineNumber(lineNumber), severity, message);
    }

    internal static int? NormalizeLineNumber(int? lineNumber)
    {
        return lineNumber is > 0 ? lineNumber : null;
    }

    /// <summary>
    ///     Parses the JSON response from the cross-file quality-filter AI call.
    ///     Returns an empty list on any parse failure (fallback: keep original comments).
    /// </summary>
    internal static List<ReviewComment> ParseQualityFilterResponse(string responseText)
    {
        return QualityFilterExecutor.ParseResponse(responseText);
    }

    /// <summary>
    ///     Runs the cross-file quality-filter AI pass on <paramref name="comments" />.
    ///     If the AI call fails or returns an empty list, falls back to the original comments.
    /// </summary>
    internal async Task<List<ReviewComment>> RunQualityFilterAsync(
        Guid jobId,
        List<ReviewComment> comments,
        ReviewSystemContext baseContext,
        IChatClient effectiveClient,
        CancellationToken ct)
    {
        return await this.GetQualityFilterExecutor().ApplyAsync(jobId, comments, baseContext, effectiveClient, ct);
    }

    private FileReviewDispatchPlanner GetDispatchPlanner()
    {
        return fileReviewDispatchPlanner ??= new FileReviewDispatchPlanner(jobRepository, protocolRecorder, fileReviewer, this._opts, logger);
    }

    private ReviewSynthesisExecutor GetSynthesisExecutor()
    {
        return reviewSynthesisExecutor ??= new ReviewSynthesisExecutor(
            jobRepository,
            protocolRecorder,
            logger,
            this._opts,
            this.GetCandidateFindingFactory(),
            this.GetQualityFilterExecutor(),
            prLevelReviewVerificationExecutor,
            deterministicReviewFindingGate,
            reviewInvariantFactProviders,
            summaryReconciliationService,
            aiRuntimeResolver,
            chatClient,
            new SemanticFindingDeduplicator(new AiFindingMergeJudge(aiRuntimeResolver)),
            new ReviewFindingFinalizationPipeline([new RereadFinalizationCheck()], protocolRecorder),
            findingRootCauseGrouper: new AiFindingRootCauseGrouper(aiRuntimeResolver));
    }

    private CandidateFindingFactory GetCandidateFindingFactory()
    {
        return candidateFindingFactory ??= new CandidateFindingFactory(reviewClaimExtractor);
    }

    private QualityFilterExecutor GetQualityFilterExecutor()
    {
        return qualityFilterExecutor ??= new QualityFilterExecutor(this._opts, logger);
    }

    /// <summary>
    ///     Classifies a changed file into a complexity tier based on changed-line count.<br />
    ///     Thresholds: ≤30 → Low; ≤150 → Medium; &gt;150 → High.
    /// </summary>
    public static FileComplexityTier ClassifyTier(ChangedFile file)
    {
        var lines = CountChangedLines(file.UnifiedDiff);
        return lines switch
        {
            <= 30 => FileComplexityTier.Low,
            <= 150 => FileComplexityTier.Medium,
            _ => FileComplexityTier.High,
        };
    }

    /// <summary>
    ///     Counts the number of added (+) or removed (-) lines in a unified diff.
    ///     Context lines and diff-header lines (<c>@@</c>, <c>---</c>, <c>+++</c>) are excluded.
    /// </summary>
    public static int CountChangedLines(string? diff)
    {
        if (string.IsNullOrEmpty(diff))
        {
            return 0;
        }

        var count = 0;
        foreach (var line in diff.AsSpan().EnumerateLines())
        {
            if (line.Length == 0)
            {
                continue;
            }

            var first = line[0];
            if (first is '+' or '-')
            {
                // Exclude +++ / --- diff-header lines // NOSONAR
                if (line.Length >= 3 && line[1] == first && line[2] == first)
                {
                    continue;
                }

                count++;
            }
        }

        return count;
    }

    /// <summary>
    ///     Removes all <see cref="CommentSeverity.Info" /> entries from the comment list.
    ///     INFO observations belong in the narrative summary, not as actionable threads.
    /// </summary>
    internal static ReviewResult StripInfoComments(ReviewResult result)
    {
        if (result.Comments.Count == 0)
        {
            return result;
        }

        var filtered = result.Comments
            .Where(c => c.Severity != CommentSeverity.Info)
            .ToList()
            .AsReadOnly();

        return filtered.Count == result.Comments.Count
            ? result
            : result with { Comments = filtered };
    }

    /// <summary>Preserves per-finding classification independently of aggregate file investigation confidence.</summary>
    internal static ReviewResult ApplyConfidenceFloor(ReviewResult result, int? finalConfidence, AiReviewOptions opts)
    {
        return ReviewCommentProcessing.ApplyConfidenceFloor(result, finalConfidence, opts);
    }
}
