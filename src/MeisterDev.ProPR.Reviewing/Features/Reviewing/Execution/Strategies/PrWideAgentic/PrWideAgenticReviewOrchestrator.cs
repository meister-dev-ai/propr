// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.PrWideAgentic;

/// <summary>
///     Runs the staged PR-wide review strategy. Stage A/B/C always execute natively. When the shared
///     verification/final-gate services are available, Stage D/E also execute natively; otherwise the
///     orchestrator falls back to the legacy delegated file-by-file result path.
/// </summary>
public sealed partial class PrWideAgenticReviewOrchestrator(
    IFileByFileReviewOrchestrator fileByFileReviewOrchestrator,
    IOptions<AiReviewOptions> options,
    ILogger<PrWideAgenticReviewOrchestrator> logger,
    IDeterministicReviewFindingGate? deterministicReviewFindingGate = null,
    IEnumerable<IReviewInvariantFactProvider>? reviewInvariantFactProviders = null,
    IReviewClaimExtractor? reviewClaimExtractor = null,
    IReviewEvidenceCollector? reviewEvidenceCollector = null,
    ISummaryReconciliationService? summaryReconciliationService = null,
    IReviewFindingVerifier? reviewFindingVerifier = null,
    IAiRuntimeResolver? aiRuntimeResolver = null,
    IReviewFileResultStore? modelEvidenceStore = null)
    : IPrWideAgenticReviewOrchestrator, IPrWideCandidateGenerator
{
    private static readonly JsonSerializerOptions FinalGateJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDeterministicReviewFindingGate? _deterministicReviewFindingGate = deterministicReviewFindingGate;
    private readonly ILogger<PrWideAgenticReviewOrchestrator> _logger = logger;

    private readonly AiReviewOptions _options = options.Value;
    private readonly IReviewClaimExtractor? _reviewClaimExtractor = reviewClaimExtractor;
    private readonly IReviewEvidenceCollector? _reviewEvidenceCollector = reviewEvidenceCollector;
    private readonly IReviewFindingVerifier _reviewFindingVerifier = reviewFindingVerifier ?? new DeterministicLocalReviewVerifier();

    private readonly IReadOnlyList<InvariantFact> _reviewInvariantFacts = reviewInvariantFactProviders?
                                                                              .SelectMany(provider => provider.GetFacts())
                                                                              .ToList()
                                                                          ?? [];

    private readonly ISummaryReconciliationService? _summaryReconciliationService = summaryReconciliationService;
    private readonly IAiRuntimeResolver? _aiRuntimeResolver = aiRuntimeResolver;

    /// <inheritdoc />
    public async Task<ReviewResult> ReviewAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        CancellationToken ct,
        IChatClient? overrideClient = null)
    {
        // Clone before mutating so the level applied to the standalone PR-wide strategy (which has no per-pass entry)
        // never leaks back into the caller's shared context. The strategy runs on the default review model and takes
        // the level of its purpose assignment or logical model, then the client baseline level, then the default level
        // of the configured model. Mirrors GenerateCandidatesAsync, which clones-then-mutates the pass context for the
        // same reason.
        var prWideContext = CloneContext(baseContext, baseContext.ActiveProtocolId, baseContext.ProtocolRecorder);
        prWideContext.ActiveReasoningLevel = ReasoningLevelSelection.FirstSet(
            baseContext.RuntimeCapabilities.ConfiguredReasoningLevel,
            baseContext.BaselineReasoningLevel,
            baseContext.RuntimeCapabilities.DefaultReasoningLevel);
        this.AttachGenerationCapture(job, pr, prWideContext, 0, false);
        var (ownsProtocolPass, prWideContextWithProtocol) =
            await this.BeginProtocolIfNeededAsync(job, prWideContext, overrideClient, ct);
        prWideContext = prWideContextWithProtocol;
        await ReviewReasoningTrace.RecordAsync(prWideContext, ct);

        var tokens = new TokenAccumulator();
        try
        {
            var (plan, planInputTokens, planOutputTokens, planAiCalls, planCachedInputTokens, planCacheWriteTokens, planReasoningTokens) =
                await this.CreatePlanAsync(job, pr, prWideContext, overrideClient, ct);
            tokens.AddStage(planInputTokens, planOutputTokens, planAiCalls, planCachedInputTokens, planCacheWriteTokens, planReasoningTokens);

            var (investigations, investigationInputTokens, investigationOutputTokens, investigationAiCalls, investigationToolCalls,
                    investigationCachedInputTokens, investigationCacheWriteTokens, investigationReasoningTokens) =
                await this.RunInvestigationsAsync(job, pr, prWideContext, plan, overrideClient, ct);
            tokens.AddInvestigations(
                investigationInputTokens, investigationOutputTokens, investigationAiCalls, investigationToolCalls,
                investigationCachedInputTokens, investigationCacheWriteTokens, investigationReasoningTokens);

            var (synthesis, synthesisInputTokens, synthesisOutputTokens, synthesisAiCalls, synthesisCachedInputTokens, synthesisCacheWriteTokens,
                    synthesisReasoningTokens) =
                await this.RecordSynthesisAsync(job, prWideContext, plan, investigations, overrideClient, ct);
            tokens.AddStage(
                synthesisInputTokens, synthesisOutputTokens, synthesisAiCalls, synthesisCachedInputTokens, synthesisCacheWriteTokens,
                synthesisReasoningTokens);

            ReviewResult result;
            if (this.CanRunNativeVerification())
            {
                result = await this.BuildNativeReviewResultAsync(job, pr, prWideContext, synthesis, ct);
            }
            else
            {
                result = await fileByFileReviewOrchestrator.ReviewAsync(job, pr, baseContext, ct, overrideClient);
                await this.RecordDelegatedCompletionAsync(job, prWideContext, result, ct);
            }

            await this.FinalizeProtocolAsync(ownsProtocolPass, prWideContext, "Completed", tokens, ct);
            return result;
        }
        catch
        {
            await this.FinalizeProtocolAsync(ownsProtocolPass, prWideContext, "Failed", tokens, ct);
            throw;
        }
    }

    private async Task<(bool OwnsProtocolPass, ReviewSystemContext Context)> BeginProtocolIfNeededAsync(
        ReviewJob job,
        ReviewSystemContext prWideContext,
        IChatClient? overrideClient,
        CancellationToken ct)
    {
        if (prWideContext.ActiveProtocolId.HasValue || prWideContext.ProtocolRecorder is null)
        {
            return (false, prWideContext);
        }

        try
        {
            var modelId = overrideClient is not null
                ? prWideContext.ModelId
                : prWideContext.DefaultReviewModelId ?? prWideContext.ModelId;
            var protocolId = await prWideContext.ProtocolRecorder.BeginAsync(
                job.Id,
                job.RetryCount + 1,
                "pr-wide-review",
                null,
                AiConnectionModelCategory.HighEffort,
                modelId,
                ct,
                logicalModelName: prWideContext.LogicalModelName);

            return (true, CloneContext(prWideContext, protocolId, prWideContext.ProtocolRecorder));
        }
        catch (Exception ex)
        {
            LogProtocolBeginFailed(this._logger, job.Id, ex);
            return (false, prWideContext);
        }
    }

    private async Task FinalizeProtocolAsync(
        bool ownsProtocolPass,
        ReviewSystemContext prWideContext,
        string status,
        TokenAccumulator tokens,
        CancellationToken ct)
    {
        if (!ownsProtocolPass)
        {
            return;
        }

        if (!prWideContext.ActiveProtocolId.HasValue || prWideContext.ProtocolRecorder is null)
        {
            return;
        }

        var cacheStatus = tokens.InputTokens > 0 || tokens.OutputTokens > 0
            ? CacheObservabilityStatus.Observable
            : CacheObservabilityStatus.Unobservable;

        await prWideContext.ProtocolRecorder.SetCompletedAsync(
            prWideContext.ActiveProtocolId.Value,
            status,
            tokens.InputTokens,
            tokens.OutputTokens,
            tokens.AiCalls,
            tokens.ToolCalls,
            null,
            ct,
            tokens.CachedInputTokens,
            cacheStatus,
            tokens.CacheWriteTokens,
            tokens.ReasoningTokens);
    }

    private sealed class TokenAccumulator
    {
        public long InputTokens;
        public long OutputTokens;
        public long CachedInputTokens;
        public long CacheWriteTokens;
        public long ReasoningTokens;
        public int AiCalls;
        public int ToolCalls;

        public void AddStage(long inputTokens, long outputTokens, int aiCalls, long cachedInputTokens, long cacheWriteTokens, long reasoningTokens)
        {
            InputTokens += inputTokens;
            OutputTokens += outputTokens;
            CachedInputTokens += cachedInputTokens;
            CacheWriteTokens += cacheWriteTokens;
            ReasoningTokens += reasoningTokens;
            AiCalls += aiCalls;
        }

        public void AddInvestigations(
            long inputTokens, long outputTokens, int aiCalls, int toolCalls, long cachedInputTokens, long cacheWriteTokens,
            long reasoningTokens)
        {
            InputTokens += inputTokens;
            OutputTokens += outputTokens;
            CachedInputTokens += cachedInputTokens;
            CacheWriteTokens += cacheWriteTokens;
            ReasoningTokens += reasoningTokens;
            AiCalls += aiCalls;
            ToolCalls += toolCalls;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CandidateReviewFinding>> GenerateCandidatesAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        IResolvedAiChatRuntime runtime,
        PrWideGenerationBudget budget,
        int unionPassIndex,
        bool shadow,
        string? reasoningLevel,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(budget);

        // Bind generation to the pass's own resolved model and client; the shared disposition path (verify, gate,
        // reconcile, publish, screen) is deliberately bypassed here — the caller flows the returned candidates
        // through the synthesis inlet so a job-level pass meets per-file findings at the shared per-finding gate.
        var passContext = CloneContext(baseContext, baseContext.ActiveProtocolId, baseContext.ProtocolRecorder);
        passContext.ModelId = runtime.Model.RemoteModelId;
        passContext.LogicalModelName = runtime.LogicalModelName;
        passContext.RuntimeConnectionId = runtime.Connection?.Id;
        passContext.ConfiguredModelId = runtime.Model.Id;
        this.AttachGenerationCapture(job, pr, passContext, unionPassIndex, shadow);
        // The pass's reasoning level is applied to every stage's chat request; CloneContext carries it forward if the
        // protocol re-clone below runs. The levels the model accepts and the protocol the level travels on come from the
        // pass's own model: a level other than none on a model served through Chat Completions would reach that API.
        passContext.ActiveReasoningLevel = reasoningLevel;
        passContext.RuntimeCapabilities = passContext.RuntimeCapabilities with
        {
            ReasoningLevels = runtime.Model.ReasoningLevels,
            DefaultReasoningLevel = runtime.Model.DefaultReasoningLevel,
            PrefersResponsesApi = runtime.Capabilities?.PrefersResponsesApi ?? passContext.RuntimeCapabilities.PrefersResponsesApi,
        };
        var overrideClient = runtime.ChatClient;

        var ownsProtocolPass = false;
        var totalInputTokens = 0L;
        var totalOutputTokens = 0L;
        var totalCachedInputTokens = 0L;
        var totalCacheWriteTokens = 0L;
        var totalReasoningTokens = 0L;
        var totalAiCalls = 0;
        var totalToolCalls = 0;

        if (passContext.ProtocolRecorder is not null)
        {
            try
            {
                var protocolId = await passContext.ProtocolRecorder.BeginAsync(
                    job.Id,
                    job.RetryCount + 1,
                    "pr-wide-review",
                    null,
                    AiConnectionModelCategory.HighEffort,
                    runtime.Model.RemoteModelId,
                    ct,
                    logicalModelName: runtime.LogicalModelName);
                passContext = CloneContext(passContext, protocolId, passContext.ProtocolRecorder);
                ownsProtocolPass = true;
            }
            catch (Exception ex)
            {
                LogProtocolBeginFailed(this._logger, job.Id, ex);
            }
        }

        await ReviewReasoningTrace.RecordAsync(passContext, ct);

        try
        {
            var (plan, planInputTokens, planOutputTokens, planAiCalls, planCachedInputTokens, planCacheWriteTokens, planReasoningTokens) =
                await this.CreatePlanAsync(job, pr, passContext, overrideClient, ct);
            totalInputTokens += planInputTokens;
            totalOutputTokens += planOutputTokens;
            totalCachedInputTokens += planCachedInputTokens;
            totalCacheWriteTokens += planCacheWriteTokens;
            totalReasoningTokens += planReasoningTokens;
            totalAiCalls += planAiCalls;

            plan = ApplyBudget(plan, budget);

            var (investigations, investigationInputTokens, investigationOutputTokens, investigationAiCalls, investigationToolCalls,
                    investigationCachedInputTokens, investigationCacheWriteTokens, investigationReasoningTokens) =
                await this.RunInvestigationsAsync(job, pr, passContext, plan, overrideClient, ct);
            totalInputTokens += investigationInputTokens;
            totalOutputTokens += investigationOutputTokens;
            totalCachedInputTokens += investigationCachedInputTokens;
            totalCacheWriteTokens += investigationCacheWriteTokens;
            totalReasoningTokens += investigationReasoningTokens;
            totalAiCalls += investigationAiCalls;
            totalToolCalls += investigationToolCalls;

            var (synthesis, synthesisInputTokens, synthesisOutputTokens, synthesisAiCalls, synthesisCachedInputTokens, synthesisCacheWriteTokens,
                    synthesisReasoningTokens) =
                await this.RecordSynthesisAsync(job, passContext, plan, investigations, overrideClient, ct);
            totalInputTokens += synthesisInputTokens;
            totalOutputTokens += synthesisOutputTokens;
            totalCachedInputTokens += synthesisCachedInputTokens;
            totalCacheWriteTokens += synthesisCacheWriteTokens;
            totalReasoningTokens += synthesisReasoningTokens;
            totalAiCalls += synthesisAiCalls;

            var changedRanges = ReviewDiffProcessor.BuildChangedLineRangesByPath(pr.ChangedFiles);
            var candidates = synthesis.CandidateFindings
                .Select((candidate, index) => candidate.ToCandidateReviewFinding(
                    new CandidateFindingProvenance(
                        CandidateFindingProvenance.PrWidePassOrigin,
                        "pr_wide_pass",
                        reviewPassKind: ReviewPassKind.MultiPassUnion,
                        unionPassIndex: unionPassIndex,
                        unionLens: ReviewPassScope.PrWide,
                        shadow: shadow,
                        originModelId: runtime.Model.RemoteModelId,
                        originLogicalModelName: runtime.LogicalModelName),
                    findingId: $"finding-prw-{unionPassIndex:D2}-{index + 1:D3}",
                    scopeRelation: ClassifyCandidateScope(candidate, changedRanges)))
                .ToList();

            // A shadow pass runs and records its full generation trace above, but the caller never publishes its
            // candidates; record its catch count so the shadow pass is visible in the protocol.
            if (shadow)
            {
                await this.RecordShadowPassCompletedAsync(passContext, unionPassIndex, runtime.Model.RemoteModelId, candidates.Count, ct);
            }

            if (ownsProtocolPass && passContext.ActiveProtocolId.HasValue && passContext.ProtocolRecorder is not null)
            {
                await passContext.ProtocolRecorder.SetCompletedAsync(
                    passContext.ActiveProtocolId.Value,
                    "Completed",
                    totalInputTokens,
                    totalOutputTokens,
                    totalAiCalls,
                    totalToolCalls,
                    null,
                    ct,
                    totalCachedInputTokens,
                    (totalInputTokens > 0 || totalOutputTokens > 0) ? CacheObservabilityStatus.Observable : CacheObservabilityStatus.Unobservable,
                    totalCacheWriteTokens,
                    totalReasoningTokens);
            }

            return candidates;
        }
        catch when (ownsProtocolPass && passContext.ActiveProtocolId.HasValue && passContext.ProtocolRecorder is not null)
        {
            await passContext.ProtocolRecorder.SetCompletedAsync(
                passContext.ActiveProtocolId.Value,
                "Failed",
                totalInputTokens,
                totalOutputTokens,
                totalAiCalls,
                totalToolCalls,
                null,
                ct,
                totalCachedInputTokens,
                (totalInputTokens > 0 || totalOutputTokens > 0) ? CacheObservabilityStatus.Observable : CacheObservabilityStatus.Unobservable,
                totalCacheWriteTokens,
                totalReasoningTokens);

            throw;
        }
    }

    // Trims a generated plan to the caps for a job-level pass so generation stays bounded regardless of what the
    // planning stage proposed: at most MaxInvestigations tasks, each opening at most MaxSeedFilesPerInvestigation
    // files with at most MaxToolCallsPerInvestigation bounded tool calls.
    private static PrWideReviewPlan ApplyBudget(PrWideReviewPlan plan, PrWideGenerationBudget budget)
    {
        if (plan.InvestigationTasks.Count == 0)
        {
            return plan;
        }

        var cappedTasks = plan.InvestigationTasks
            .Take(Math.Max(0, budget.MaxInvestigations))
            .Select(task => task with
            {
                SeedFilePaths = task.SeedFilePaths.Take(Math.Max(0, budget.MaxSeedFilesPerInvestigation)).ToList(),
                MaxToolCalls = Math.Min(task.MaxToolCalls, Math.Max(0, budget.MaxToolCallsPerInvestigation)),
            })
            .ToList();

        return plan with { InvestigationTasks = cappedTasks };
    }

    private async Task RecordShadowPassCompletedAsync(
        ReviewSystemContext context,
        int unionPassIndex,
        string? modelId,
        int catchCount,
        CancellationToken ct)
    {
        if (!context.ActiveProtocolId.HasValue || context.ProtocolRecorder is null)
        {
            return;
        }

        await context.ProtocolRecorder.RecordReviewStrategyEventAsync(
            context.ActiveProtocolId.Value,
            ReviewProtocolEventNames.PassShadowCompleted,
            JsonSerializer.Serialize(
                new
                {
                    scope = "pr_wide",
                    passIndex = unionPassIndex,
                }),
            JsonSerializer.Serialize(
                new
                {
                    modelId,
                    catchCount,
                    published = false,
                }),
            null,
            ct);
    }

    private async Task<(PrWideReviewPlan Plan, long InputTokens, long OutputTokens, int AiCalls, long CachedInputTokens, long CacheWriteTokens, long
        ReasoningTokens)> CreatePlanAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        IChatClient? overrideClient,
        CancellationToken ct)
    {
        var effectiveClient = overrideClient ?? baseContext.DefaultReviewChatClient ?? baseContext.TierChatClient;
        if (effectiveClient is not null)
        {
            try
            {
                var messages = new[]
                {
                    new ChatMessage(ChatRole.System, ReviewPrompts.BuildPrWidePlanningSystemPrompt(baseContext)),
                    new ChatMessage(ChatRole.User, ReviewPrompts.BuildPrWidePlanningUserMessage(pr)),
                };
                await PromptStageEvidenceRecorder.RecordAsync(baseContext, "pr_wide_planning_system", messages[0].Text, null, ct);
                await PromptStageEvidenceRecorder.RecordAsync(baseContext, "pr_wide_planning_user", null, messages[1].Text, ct);
                var response = await effectiveClient.GetResponseAsync(
                    messages,
                    new ChatOptions { ModelId = baseContext.ModelId }.ApplyReasoning(
                        baseContext.CapturesReasoning(this._options),
                        baseContext.ActiveReasoningLevel,
                        baseContext.RuntimeCapabilities.ReasoningLevels,
                        baseContext.RuntimeCapabilities.PrefersResponsesApi), ct);
                await this.RecordAiResponseAsync(baseContext, 1, messages, response, "pr_wide_planning", ct);
                var usage = AiTokenUsageExtractor.FromResponse(response);
                var inputTokens = usage.InputTokens;
                var outputTokens = usage.OutputTokens;
                var cachedInputTokens = usage.CachedInputTokens;
                var cacheWriteTokens = usage.CacheWriteTokens;
                var reasoningTokens = usage.ReasoningTokens;

                if (PrWideArtifactParser.TryParsePlan(response.Text, out var parsedPlan) && parsedPlan is not null)
                {
                    return (await this.RecordPlanAsync(job, baseContext, parsedPlan, ct), inputTokens, outputTokens, 1, cachedInputTokens, cacheWriteTokens,
                        reasoningTokens);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Honor cancellation: a superseded/cancelled review must stop here rather than burn tokens
                // on the fallback path (and every later stage).
                throw;
            }
            catch (Exception ex)
            {
                LogStageFallback(this._logger, "planning", job.Id, ex.Message);
            }
        }

        var manifest = pr.AllPrFileSummaries;
        var prioritizedFiles = manifest
            .OrderByDescending(summary => ScoreFilePriority(summary.Path, pr))
            .ThenBy(summary => summary.Path, StringComparer.Ordinal)
            .ToList();

        var taskCount = Math.Min(2, prioritizedFiles.Count);
        var tasks = prioritizedFiles
            .Take(taskCount)
            .Select((summary, index) =>
            {
                var concern = BuildConcern(summary.Path);
                return new PrWideInvestigationTask(
                    $"task-{index + 1:D3}",
                    "concern",
                    concern,
                    [summary.Path],
                    [BoundedReviewContextTools.GetFileContentToolName, BoundedReviewContextTools.GetFileTreeToolName],
                    1);
            })
            .ToList();

        var plan = new PrWideReviewPlan(
            "plan-001",
            tasks.Select(task => task.Concern).ToList(),
            prioritizedFiles.Select(summary => summary.Path).ToList(),
            tasks,
            tasks.Count == 0 ? "No risky changed areas required deeper investigation." : null);

        return (await this.RecordPlanAsync(job, baseContext, plan, ct), 0, 0, 0, 0, 0, 0);
    }

    private async Task<(IReadOnlyList<PrWideInvestigationResult> Results, long InputTokens, long OutputTokens, int AiCalls, int ToolCalls, long
            CachedInputTokens, long CacheWriteTokens, long ReasoningTokens)>
        RunInvestigationsAsync(
            ReviewJob job,
            PullRequest pr,
            ReviewSystemContext baseContext,
            PrWideReviewPlan plan,
            IChatClient? overrideClient,
            CancellationToken ct)
    {
        if (plan.InvestigationTasks.Count == 0)
        {
            return ([], 0, 0, 0, 0, 0, 0, 0);
        }

        var results = new List<PrWideInvestigationResult>(plan.InvestigationTasks.Count);
        long totalInputTokens = 0;
        long totalOutputTokens = 0;
        long totalCachedInputTokens = 0;
        long totalCacheWriteTokens = 0;
        long totalReasoningTokens = 0;
        var totalAiCalls = 0;
        var totalToolCalls = 0;
        foreach (var task in plan.InvestigationTasks)
        {
            await this.RecordStageEventAsync(
                baseContext,
                ReviewProtocolEventNames.PrWideInvestigationLaunched,
                new
                {
                    strategy = "pr_wide_agentic",
                    stage = "investigation",
                    jobId = job.Id,
                    taskId = task.Id,
                    taskType = task.TaskType,
                    concern = task.Concern,
                },
                new
                {
                    allowedTools = task.AllowedTools,
                    budget = new { maxToolCalls = task.MaxToolCalls },
                    scope = task.SeedFilePaths,
                },
                ct);

            var (investigation, inputTokens, outputTokens, aiCalls, cachedInputTokens, cacheWriteTokens, reasoningTokens) =
                await this.RunSingleInvestigationAsync(pr, baseContext, plan, task, overrideClient, ct);
            var taskOrdinal = results.Count + 1;
            var candidateIdentityMappings = investigation.CandidateFindings.Select((candidate, index) => new
            {
                localId = candidate.Id,
                id = string.Create(CultureInfo.InvariantCulture, $"candidate-investigation-{taskOrdinal:D3}-{index + 1:D3}"),
            }).ToList();
            var unambiguousLocalIds = candidateIdentityMappings.GroupBy(mapping => mapping.localId, StringComparer.Ordinal)
                .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().id, StringComparer.Ordinal);
            investigation = investigation with
            {
                CandidateFindings = investigation.CandidateFindings.Select((candidate, index) => candidate with
                {
                    Id = candidateIdentityMappings[index].id,
                    EvidenceReference = candidate.EvidenceReference is { } evidence
                        ? new EvidenceReference(
                            evidence.SupportingFindingIds.Select(id => unambiguousLocalIds.GetValueOrDefault(id, id)).ToList(),
                            evidence.SupportingFiles, evidence.EvidenceResolutionState, evidence.EvidenceSource)
                        : candidate.EvidenceReference!,
                }).ToList(),
            };
            results.Add(investigation);
            totalInputTokens += inputTokens;
            totalOutputTokens += outputTokens;
            totalCachedInputTokens += cachedInputTokens;
            totalCacheWriteTokens += cacheWriteTokens;
            totalReasoningTokens += reasoningTokens;
            totalAiCalls += aiCalls;
            totalToolCalls += investigation.ToolUsage.Count(usage => string.Equals(
                usage.Status, BoundedReviewContextTools.SuccessStatus, StringComparison.Ordinal));

            await this.RecordStageEventAsync(
                baseContext,
                ReviewProtocolEventNames.PrWideInvestigationResult,
                new
                {
                    strategy = "pr_wide_agentic",
                    stage = "investigation",
                    jobId = job.Id,
                    taskId = investigation.TaskId,
                    taskOrdinal,
                    status = investigation.Status,
                },
                new
                {
                    evidenceCount = investigation.Evidence.Count,
                    candidateIssueCount = investigation.CandidateFindings.Count,
                    candidateIdentityMappings,
                    toolUsage = investigation.ToolUsage,
                    degraded = investigation.Degraded,
                },
                ct);
        }

        return (results, totalInputTokens, totalOutputTokens, totalAiCalls, totalToolCalls, totalCachedInputTokens, totalCacheWriteTokens,
            totalReasoningTokens);
    }

    private async Task<(PrWideInvestigationResult Result, long InputTokens, long OutputTokens, int AiCalls, long CachedInputTokens, long CacheWriteTokens, long
        ReasoningTokens)> RunSingleInvestigationAsync(
        PullRequest pr,
        ReviewSystemContext baseContext,
        PrWideReviewPlan plan,
        PrWideInvestigationTask task,
        IChatClient? overrideClient,
        CancellationToken ct)
    {
        var stage = "investigation-" + ModelReviewCapture.Digest(task.Id)[..16];
        var started = DateTimeOffset.UtcNow;
        await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Unknown, [], ct);
        var reviewTools = baseContext.ReviewTools;
        if (reviewTools is null)
        {
            await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Skipped, [], ct);
            return (new PrWideInvestigationResult(task.Id, "degraded", [], [], [], true), 0, 0, 0, 0, 0, 0);
        }

        var boundedTools = new BoundedReviewContextTools(
            reviewTools,
            task.AllowedTools,
            task.MaxToolCalls,
            task.SeedFilePaths);

        var evidence = new List<EvidenceItem>();
        foreach (var filePath in task.SeedFilePaths)
        {
            var content = await boundedTools.GetFileContentAsync(filePath, pr.SourceBranch, 1, this._options.FileBatchLines, ct);
            if (!string.IsNullOrWhiteSpace(content))
            {
                evidence.Add(new EvidenceItem("file_content", $"Captured bounded context for {filePath}", filePath));
            }
        }

        if (evidence.Count > 0)
        {
            await this.RecordStageEventAsync(
                baseContext,
                ReviewProtocolEventNames.PrWideEvidenceCollected,
                new
                {
                    strategy = "pr_wide_agentic",
                    stage = "investigation",
                    taskId = task.Id,
                },
                new
                {
                    evidenceCount = evidence.Count,
                    evidence = evidence.Select(item => new { item.Kind, item.SourceId, item.Summary }).ToList(),
                    toolUsage = boundedTools.Attempts,
                },
                ct);
        }

        var effectiveClient = overrideClient ?? baseContext.DefaultReviewChatClient ?? baseContext.TierChatClient;
        if (effectiveClient is not null)
        {
            try
            {
                var messages = new[]
                {
                    new ChatMessage(ChatRole.System, ReviewPrompts.BuildPrWideInvestigationSystemPrompt(baseContext)),
                    new ChatMessage(ChatRole.User, ReviewPrompts.BuildPrWideInvestigationUserMessage(plan, task, pr)),
                };
                await PromptStageEvidenceRecorder.RecordAsync(baseContext, "pr_wide_investigation_system", messages[0].Text, null, ct);
                await PromptStageEvidenceRecorder.RecordAsync(baseContext, "pr_wide_investigation_user", null, messages[1].Text, ct);
                var response = await effectiveClient.GetResponseAsync(
                    messages,
                    new ChatOptions { ModelId = baseContext.ModelId }.ApplyReasoning(
                        baseContext.CapturesReasoning(this._options),
                        baseContext.ActiveReasoningLevel,
                        baseContext.RuntimeCapabilities.ReasoningLevels,
                        baseContext.RuntimeCapabilities.PrefersResponsesApi), ct);
                await this.RecordAiResponseAsync(baseContext, 1, messages, response, $"pr_wide_investigation_{task.Id}", ct);
                var usage = AiTokenUsageExtractor.FromResponse(response);
                var inputTokens = usage.InputTokens;
                var outputTokens = usage.OutputTokens;
                var cachedInputTokens = usage.CachedInputTokens;
                var cacheWriteTokens = usage.CacheWriteTokens;
                var reasoningTokens = usage.ReasoningTokens;

                if (PrWideArtifactParser.TryParseInvestigationResult(
                        response.Text, task, boundedTools.Attempts.ToList(), out var parsed, baseContext.FindingTypeVocabulary) && parsed is not null)
                {
                    await ObserveGenerationAsync(
                        baseContext, stage, started,
                        IsCompleteCandidateArray(response.Text, parsed.CandidateFindings.Count)
                            ? ModelGenerationDisposition.Completed
                            : ModelGenerationDisposition.InvalidOutput,
                        parsed.CandidateFindings, ct);
                    return (parsed, inputTokens, outputTokens, 1, cachedInputTokens, cacheWriteTokens, reasoningTokens);
                }

                await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.InvalidOutput, [], ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Cancelled, [], CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Failed, [], ct);
                LogStageFallback(this._logger, "investigation", Guid.Empty, ex.Message);
            }
        }

        IReadOnlyList<PrWideCandidateFinding> candidateFindings = evidence.Count == 0
            ? []
            :
            [
                new PrWideCandidateFinding(
                    $"candidate-{task.Id}",
                    $"Investigate cross-file concern: {task.Concern}",
                    CandidateReviewFinding.CrossCuttingCategory,
                    new ConfidenceScore("cross_file_reasoning", 70),
                    new EvidenceReference([], task.SeedFilePaths, EvidenceReference.ResolvedState, "pr_wide_investigation"),
                    task.SeedFilePaths),
            ];

        return (
            new PrWideInvestigationResult(
                task.Id,
                "completed",
                evidence,
                candidateFindings,
                boundedTools.Attempts.ToList(),
                false),
            0,
            0,
            0,
            0,
            0,
            0);
    }

    private async Task<(PrWideSynthesisResult Synthesis, long InputTokens, long OutputTokens, int AiCalls, long CachedInputTokens, long CacheWriteTokens, long
        ReasoningTokens)> RecordSynthesisAsync(
        ReviewJob job,
        ReviewSystemContext baseContext,
        PrWideReviewPlan plan,
        IReadOnlyList<PrWideInvestigationResult> investigations,
        IChatClient? overrideClient,
        CancellationToken ct)
    {
        var (synthesis, inputTokens, outputTokens, aiCalls, cachedInputTokens, cacheWriteTokens, reasoningTokens) =
            await this.SynthesizeCandidatesAsync(plan, investigations, baseContext, overrideClient, ct);
        var candidateCount = synthesis.CandidateFindings.Count;

        foreach (var candidate in synthesis.CandidateFindings)
        {
            await this.RecordStageEventAsync(
                baseContext,
                ReviewProtocolEventNames.PrWideCandidateMerged,
                new
                {
                    strategy = "pr_wide_agentic",
                    stage = "synthesis",
                    jobId = job.Id,
                    findingId = candidate.Id,
                },
                new
                {
                    canonicalFindingId = candidate.Id,
                    mergedSourceIds = investigations
                        .Where(result => result.CandidateFindings.Any(finding => finding.Id == candidate.Id))
                        .Select(result => result.TaskId)
                        .ToList(),
                    mergeReason = "central_synthesis",
                    preservedProvenance = candidate.RelatedFilePaths,
                },
                ct);
        }

        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWideSynthesisCompleted,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "synthesis",
                jobId = job.Id,
                planId = plan.PlanId,
            },
            new
            {
                candidateCount,
                mergedDuplicateCount = Math.Max(0, investigations.Sum(result => result.CandidateFindings.Count) - synthesis.CandidateFindings.Count),
                conflictCount = 0,
                rankedCandidateIds = synthesis.CandidateFindings
                    .Select(candidate => candidate.Id)
                    .ToList(),
                stageMetrics = new
                {
                    investigationCount = investigations.Count,
                    degradedCount = investigations.Count(result => result.Degraded),
                },
            },
            ct);

        LogArtifactsRecorded(this._logger, job.Id);
        return (synthesis, inputTokens, outputTokens, aiCalls, cachedInputTokens, cacheWriteTokens, reasoningTokens);
    }

    private async Task RecordDelegatedCompletionAsync(
        ReviewJob job,
        ReviewSystemContext baseContext,
        ReviewResult result,
        CancellationToken ct)
    {
        var publishableCommentCount = result.Comments.Count;
        var inlineCommentCount = result.Comments.Count(IsInlineComment);
        var prLevelCommentCount = publishableCommentCount - inlineCommentCount;
        var severityCounts = result.Comments
            .GroupBy(comment => comment.Severity.ToString(), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWideVerificationCompleted,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "verification",
                jobId = job.Id,
                delegatedTo = "file_by_file",
                status = "completed",
            },
            new
            {
                delegatedTo = "file_by_file",
                publishableCommentCount,
                severityCounts,
                carriedForwardFileCount = result.CarriedForwardFilePaths.Count,
            },
            ct);

        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWideFinalGateDecision,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "final_gate",
                jobId = job.Id,
                delegatedTo = "file_by_file",
                status = "completed",
            },
            new
            {
                delegatedTo = "file_by_file",
                publishableCommentCount,
                inlineCommentCount,
                prLevelCommentCount,
            },
            ct);

        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWideSummaryReconciled,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "summary_reconciliation",
                jobId = job.Id,
                delegatedTo = "file_by_file",
                status = "completed",
            },
            new
            {
                delegatedTo = "file_by_file",
                summaryPresent = !string.IsNullOrWhiteSpace(result.Summary),
                summaryLength = result.Summary.Length,
                summaryPreview = CreateSummaryPreview(result.Summary),
                carriedForwardFileCount = result.CarriedForwardFilePaths.Count,
            },
            ct);

        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWidePublicationPrepared,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "publication_preparation",
                jobId = job.Id,
                delegatedTo = "file_by_file",
                status = "completed",
            },
            new
            {
                delegatedTo = "file_by_file",
                publishableCommentCount,
                inlineCommentCount,
                prLevelCommentCount,
                summaryOnlyCount = 0,
            },
            ct);
    }

    private async Task RecordNativeCompletionAsync(
        ReviewJob job,
        ReviewSystemContext baseContext,
        IReadOnlyList<CandidateReviewFinding> candidateFindings,
        IReadOnlyList<FinalGateDecision> gateDecisions,
        SummaryReconciliationResult reconciliation,
        ReviewResult result,
        CancellationToken ct)
    {
        var decisionsByFindingId = gateDecisions.ToDictionary(decision => decision.FindingId, StringComparer.Ordinal);
        foreach (var finding in candidateFindings)
        {
            if (!decisionsByFindingId.TryGetValue(finding.FindingId, out var decision))
            {
                continue;
            }

            await this.RecordStageEventAsync(
                baseContext,
                ReviewProtocolEventNames.PrWideVerificationCompleted,
                new
                {
                    strategy = "pr_wide_agentic",
                    stage = "verification",
                    jobId = job.Id,
                    findingId = finding.FindingId,
                    claimOutcome = finding.VerificationOutcome?.OutcomeKind ?? VerificationOutcome.NotApplicableKind,
                },
                new
                {
                    findingId = finding.FindingId,
                    claimId = finding.VerificationOutcome?.ClaimId,
                    recommendedDisposition = finding.VerificationOutcome?.RecommendedDisposition ?? decision.Disposition,
                    outcomeKind = finding.VerificationOutcome?.OutcomeKind ?? VerificationOutcome.NotApplicableKind,
                    reasonCodes = finding.VerificationOutcome?.ReasonCodes ?? decision.ReasonCodes,
                    evidenceStrength = finding.VerificationOutcome?.EvidenceStrength,
                    degraded = finding.VerificationOutcome?.Degraded ?? false,
                },
                ct);

            await this.RecordStageEventAsync(
                baseContext,
                ReviewProtocolEventNames.PrWideFinalGateDecision,
                new
                {
                    strategy = "pr_wide_agentic",
                    stage = "final_gate",
                    jobId = job.Id,
                    findingId = finding.FindingId,
                },
                new
                {
                    findingId = finding.FindingId,
                    finalDisposition = decision.Disposition,
                    reasonCodes = decision.ReasonCodes,
                    duplicateState = "not_evaluated",
                    includedInFinalSummary = reconciliation.SummaryOnlyFindingIds.Contains(finding.FindingId, StringComparer.Ordinal),
                },
                ct);
        }

        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWideSummaryReconciled,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "summary_reconciliation",
                jobId = job.Id,
            },
            new
            {
                removedDroppedFindingIds = reconciliation.DroppedFindingIds,
                retainedSummaryOnlyCount = reconciliation.SummaryOnlyFindingIds.Count,
                rewritePerformed = reconciliation.RewritePerformed,
                summaryRuleSource = reconciliation.RuleSource,
                finalSummaryDigest = CreateSummaryPreview(reconciliation.FinalSummary),
            },
            ct);

        var publishableCommentCount = result.Comments.Count;
        var inlineCommentCount = result.Comments.Count(IsInlineComment);
        var prLevelCommentCount = publishableCommentCount - inlineCommentCount;
        var summaryOnlyCount = gateDecisions.Count(decision => string.Equals(
            decision.Disposition, FinalGateDecision.SummaryOnlyDisposition, StringComparison.Ordinal));
        var droppedCount = gateDecisions.Count(decision => string.Equals(decision.Disposition, FinalGateDecision.DropDisposition, StringComparison.Ordinal));

        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWidePublicationPrepared,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "publication_preparation",
                jobId = job.Id,
            },
            new
            {
                publishableCommentCount,
                publishableInlineCount = inlineCommentCount,
                publishablePrLevelCount = prLevelCommentCount,
                summaryOnlyCount,
                droppedCount,
            },
            ct);
    }

    private async Task<(PrWideSynthesisResult Synthesis, long InputTokens, long OutputTokens, int AiCalls, long CachedInputTokens, long CacheWriteTokens, long
        ReasoningTokens)> SynthesizeCandidatesAsync(
        PrWideReviewPlan plan,
        IReadOnlyList<PrWideInvestigationResult> investigations,
        ReviewSystemContext baseContext,
        IChatClient? overrideClient,
        CancellationToken ct)
    {
        const string stage = "synthesis";
        var started = DateTimeOffset.UtcNow;
        await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Unknown, [], ct);
        var effectiveClient = overrideClient ?? baseContext.DefaultReviewChatClient ?? baseContext.TierChatClient;
        if (effectiveClient is not null)
        {
            try
            {
                var messages = new[]
                {
                    new ChatMessage(ChatRole.System, ReviewPrompts.BuildPrWideSynthesisSystemPrompt(baseContext)),
                    new ChatMessage(ChatRole.User, ReviewPrompts.BuildPrWideSynthesisUserMessage(plan, investigations)),
                };
                await PromptStageEvidenceRecorder.RecordAsync(baseContext, "pr_wide_synthesis_system", messages[0].Text, null, ct);
                await PromptStageEvidenceRecorder.RecordAsync(baseContext, "pr_wide_synthesis_user", null, messages[1].Text, ct);
                var response = await effectiveClient.GetResponseAsync(
                    messages,
                    new ChatOptions { ModelId = baseContext.ModelId }.ApplyReasoning(
                        baseContext.CapturesReasoning(this._options),
                        baseContext.ActiveReasoningLevel,
                        baseContext.RuntimeCapabilities.ReasoningLevels,
                        baseContext.RuntimeCapabilities.PrefersResponsesApi), ct);
                await this.RecordAiResponseAsync(baseContext, 1, messages, response, "pr_wide_synthesis", ct);
                var usage = AiTokenUsageExtractor.FromResponse(response);
                var inputTokens = usage.InputTokens;
                var outputTokens = usage.OutputTokens;
                var cachedInputTokens = usage.CachedInputTokens;
                var cacheWriteTokens = usage.CacheWriteTokens;
                var reasoningTokens = usage.ReasoningTokens;

                if (PrWideArtifactParser.TryParseSynthesisResult(response.Text, out var parsed, baseContext.FindingTypeVocabulary) && parsed is not null)
                {
                    var sources = investigations.SelectMany(result => result.CandidateFindings).ToList();
                    parsed = parsed with
                    {
                        CandidateFindings = parsed.CandidateFindings.Select(finding =>
                        {
                            var unchanged = sources.Where(source => source.Message == finding.Message && source.FilePath == finding.FilePath
                                                                                                      && source.LineNumber == finding.LineNumber).Take(2)
                                .ToList();
                            return finding with
                            {
                                FindingClassification = FindingTypeClassificationPreserver.Preserve(
                                    finding.FindingClassification, unchanged.Count == 1 ? unchanged[0].FindingClassification : null,
                                    sources.Where(source =>
                                            finding.EvidenceReference?.SupportingFindingIds?.Contains(source.Id, StringComparer.Ordinal) == true)
                                        .Select(source => source.FindingClassification)),
                            };
                        }).ToList(),
                    };
                    await ObserveGenerationAsync(
                        baseContext, stage, started,
                        IsCompleteCandidateArray(response.Text, parsed.CandidateFindings.Count)
                            ? ModelGenerationDisposition.Completed
                            : ModelGenerationDisposition.InvalidOutput,
                        parsed.CandidateFindings, ct);
                    if (parsed.CandidateFindings.Count > 0)
                    {
                        return (parsed, inputTokens, outputTokens, 1, cachedInputTokens, cacheWriteTokens, reasoningTokens);
                    }
                }
                else
                {
                    await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.InvalidOutput, [], ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Cancelled, [], CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Failed, [], ct);
                LogStageFallback(this._logger, "synthesis", Guid.Empty, ex.Message);
            }
        }

        else
        {
            await ObserveGenerationAsync(baseContext, stage, started, ModelGenerationDisposition.Skipped, [], ct);
        }

        var candidates = investigations
            .SelectMany(result => result.CandidateFindings)
            .GroupBy(finding => finding.Message, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.Confidence.Score).First())
            .ToList();

        return (
            new PrWideSynthesisResult(
                candidates.Count == 0
                    ? "No PR-wide candidate findings were synthesized."
                    : $"PR-wide synthesis produced {candidates.Count} candidate finding(s).",
                candidates),
            0,
            0,
            0,
            0,
            0,
            0);
    }

    private async Task RecordAiResponseAsync(
        ReviewSystemContext context,
        int iteration,
        IReadOnlyList<ChatMessage> messages,
        ChatResponse response,
        string eventName,
        CancellationToken ct)
    {
        if (!context.ActiveProtocolId.HasValue || context.ProtocolRecorder is null)
        {
            return;
        }

        var inputSample = GetInputSample(messages);
        var systemPrompt = GetSystemPrompt(messages);
        var outputSample = AssistantTurnOutputRecord.Build(
                               response.Messages.LastOrDefault(),
                               context.CapturesReasoning(this._options),
                               this._options.MaxReasoningSummaryChars)
                           ?? response.Text;
        var usage = AiTokenUsageExtractor.FromResponse(response);

        await context.ProtocolRecorder.RecordAiCallAsync(
            context.ActiveProtocolId.Value,
            iteration,
            response.Usage?.InputTokenCount,
            response.Usage?.OutputTokenCount,
            inputSample,
            systemPrompt,
            outputSample,
            ct,
            eventName,
            cachedInputTokens: usage.IsEstimated ? null : usage.CachedInputTokens,
            cacheWriteTokens: usage.IsEstimated ? null : usage.CacheWriteTokens,
            reasoningTokens: usage.IsEstimated ? null : usage.ReasoningTokens);
    }

    private static string? GetInputSample(IReadOnlyList<ChatMessage> messages)
    {
        var combined = string.Join(
            "\n\n",
            messages.SelectMany(message => message.Contents).Select(RenderContent).Where(text => !string.IsNullOrWhiteSpace(text)));

        return combined.Length > 0 ? TrimToSampleLength(combined) : null;
    }

    private static string? GetSystemPrompt(IReadOnlyList<ChatMessage> messages)
    {
        var prompt = string.Join(
            "\n\n",
            messages.Where(message => message.Role == ChatRole.System).SelectMany(message => message.Contents).Select(RenderContent)
                .Where(text => !string.IsNullOrWhiteSpace(text)));
        return prompt.Length == 0 ? null : TrimToSampleLength(prompt);
    }

    private static string TrimToSampleLength(string text)
    {
        return text.Length <= 4000 ? text : text[..4000];
    }

    private static string? RenderContent(AIContent content)
    {
        return content switch
        {
            TextContent text => text.Text,
            DataContent data => data.Uri,
            _ => content.ToString(),
        };
    }

    private bool CanRunNativeVerification()
    {
        return this._deterministicReviewFindingGate is not null
               && this._reviewClaimExtractor is not null
               && this._reviewEvidenceCollector is not null
               && this._reviewFindingVerifier is not null
               && this._summaryReconciliationService is not null;
    }

    private async Task<ReviewResult> BuildNativeReviewResultAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext baseContext,
        PrWideSynthesisResult synthesis,
        CancellationToken ct)
    {
        var candidateFindings = synthesis.CandidateFindings
            .Select(candidate => candidate.ToCandidateReviewFinding(
                new CandidateFindingProvenance(CandidateFindingProvenance.SynthesizedCrossCuttingOrigin, "pr_wide_synthesis")))
            .ToList();

        var challenges = synthesis.FindingChallenges.ToDictionary(challenge => challenge.FindingId, StringComparer.Ordinal);
        candidateFindings = candidateFindings.Select(candidate => candidate with
        {
            VerificationChallenge = challenges.GetValueOrDefault(candidate.FindingId),
            ProducedWithRepositoryTools = baseContext.ReviewTools is not null,
        }).ToList();
        var beforeVerification = candidateFindings.ToDictionary(candidate => candidate.FindingId, StringComparer.Ordinal);

        candidateFindings = await this.VerifyCandidateFindingsAsync(candidateFindings, baseContext, pr, job.ClientId, ct);
        if (baseContext.ActiveProtocolId is { } protocolId && baseContext.ProtocolRecorder is { } recorder)
        {
            foreach (var challenge in synthesis.FindingChallenges)
            {
                var before = beforeVerification.GetValueOrDefault(challenge.FindingId);
                var after = candidateFindings.SingleOrDefault(candidate => candidate.FindingId == challenge.FindingId);
                await recorder.RecordVerificationEventAsync(
                    protocolId, "synthesis_finding_reconsideration",
                    JsonSerializer.Serialize(
                        new
                        {
                            challenge.FindingId, challenge.Reason, challenge.Counterevidence,
                            status = before is null ? "unknown_finding_id" : "verified_after_synthesis"
                        }),
                    JsonSerializer.Serialize(
                        new
                        {
                            confidenceBefore = before?.RiskAssessment, confidenceAfter = after?.RiskAssessment,
                            outcome = after?.VerificationOutcome
                        }), null, ct);
            }
        }

        var gateDecisions = await this._deterministicReviewFindingGate!.EvaluateAsync(candidateFindings, this._reviewInvariantFacts, ct);
        var reconciliation = ReviewSummaryGrounding.Ground(
            this._summaryReconciliationService!.Reconcile(synthesis.Summary, candidateFindings, gateDecisions, synthesis.SummaryFindingIds),
            candidateFindings,
            gateDecisions);

        if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
        {
            await this.RecordFinalGateProtocolAsync(
                baseContext.ProtocolRecorder,
                baseContext.ActiveProtocolId.Value,
                candidateFindings,
                gateDecisions,
                reconciliation,
                ct);
        }

        // Collapse near-identical findings that more than one pass (baseline and verification) anchored to
        // the same file into a single comment before publishing; the protocol trace above still records
        // every finding.
        var publishedComments = FindingDeduplicator.CollapseSameFileDuplicates(MaterializePublishedComments(candidateFindings, gateDecisions));
        var result = new ReviewResult(reconciliation.FinalSummary, publishedComments)
        {
            WithheldFindings = WithheldReviewFindingMapper.Materialize(candidateFindings, gateDecisions),
        };

        await this.RecordNativeCompletionAsync(job, baseContext, candidateFindings, gateDecisions, reconciliation, result, ct);
        return result;
    }

    private async Task<PrWideReviewPlan> RecordPlanAsync(
        ReviewJob job,
        ReviewSystemContext baseContext,
        PrWideReviewPlan plan,
        CancellationToken ct)
    {
        await this.RecordStageEventAsync(
            baseContext,
            ReviewProtocolEventNames.PrWidePlanCreated,
            new
            {
                strategy = "pr_wide_agentic",
                stage = "planning",
                jobId = job.Id,
                planId = plan.PlanId,
            },
            new
            {
                planId = plan.PlanId,
                concerns = plan.Concerns,
                changedAreas = plan.ChangedAreas,
                investigationTasks = plan.InvestigationTasks,
                noInvestigationReason = plan.NoInvestigationReason,
            },
            ct);

        return plan;
    }

    private async Task<List<CandidateReviewFinding>> VerifyCandidateFindingsAsync(
        IReadOnlyList<CandidateReviewFinding> synthesizedFindings,
        ReviewSystemContext baseContext,
        PullRequest pr,
        Guid clientId,
        CancellationToken ct)
    {
        if (synthesizedFindings.Count == 0 || this._reviewClaimExtractor is null)
        {
            return synthesizedFindings.ToList();
        }

        var screenedFindings = this.ApplyDeterministicScreening(synthesizedFindings, pr, baseContext);
        var verificationContext = this.BuildVerificationContext(baseContext, pr, clientId);
        var verified = new List<CandidateReviewFinding>(screenedFindings.Count);

        foreach (var finding in screenedFindings)
        {
            verified.Add(await this.VerifySingleFindingAsync(finding, baseContext, pr, verificationContext, ct));
        }

        return verified;
    }

    // The evidence judge decides PR-wide findings as it decides file findings: on the verification model, with the review
    // tools of this strategy for its lookups and the pull request text as statements of intent.
    private ReviewVerificationContext BuildVerificationContext(ReviewSystemContext baseContext, PullRequest pr, Guid clientId)
    {
        return new ReviewVerificationContext(
            baseContext.ReviewTools,
            pr.SourceBranch,
            baseContext.DefaultReviewChatClient ?? baseContext.TierChatClient,
            baseContext.DefaultReviewModelId ?? baseContext.ModelId ?? this._options.ModelId,
            clientId,
            this._aiRuntimeResolver,
            new ReviewVerificationIntent(pr.Title, pr.Description, pr.LinkedItems ?? [], null, null),
            baseContext.ActiveProtocolId,
            PassReviewedWithRepositoryTools: baseContext.ReviewTools is not null,
            ReasoningLevels: baseContext.RuntimeCapabilities.ReasoningLevels,
            DefaultReasoningLevel: baseContext.RuntimeCapabilities.DefaultReasoningLevel);
    }

    private async Task<CandidateReviewFinding> VerifySingleFindingAsync(
        CandidateReviewFinding finding,
        ReviewSystemContext baseContext,
        PullRequest pr,
        ReviewVerificationContext verificationContext,
        CancellationToken ct)
    {
        if (finding.VerificationOutcome is not null)
        {
            return finding;
        }

        IReadOnlyList<ClaimDescriptor> claims;
        try
        {
            claims = this._reviewClaimExtractor!.ExtractClaims(finding);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
            {
                await baseContext.ProtocolRecorder.RecordVerificationEventAsync(
                    baseContext.ActiveProtocolId.Value,
                    ReviewProtocolEventNames.VerificationDegraded,
                    JsonSerializer.Serialize(
                        new
                        {
                            findingId = finding.FindingId,
                            stage = DetermineVerificationStage(finding),
                            degradedComponent = "claim_extraction",
                        }),
                    null,
                    ex.Message,
                    ct);
            }

            return WithVerificationOutcome(
                finding,
                VerificationOutcome.DegradedUnresolved(
                    finding.FindingId,
                    VerificationOutcome.DeterministicRulesEvaluator,
                    ReviewFindingGateReasonCodes.VerificationDegraded,
                    $"PR-wide claim extraction degraded: {ex.Message}"));
        }

        if (claims.Count == 0)
        {
            return WithVerificationOutcome(finding, CreateNoClaimsVerificationOutcome(finding));
        }

        if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
        {
            await baseContext.ProtocolRecorder.RecordVerificationEventAsync(
                baseContext.ActiveProtocolId.Value,
                ReviewProtocolEventNames.VerificationClaimsExtracted,
                JsonSerializer.Serialize(
                    new
                    {
                        findingId = finding.FindingId,
                        filePath = finding.FilePath,
                        claimCount = claims.Count,
                    }),
                JsonSerializer.Serialize(claims, FinalGateJsonOptions),
                null,
                ct);
        }

        var claim = claims[0];
        if (string.Equals(claim.Stage, ClaimDescriptor.LocalStage, StringComparison.Ordinal))
        {
            return await this.VerifyLocalClaimAsync(finding, claims, claim, baseContext, verificationContext, ct);
        }

        if (this._reviewEvidenceCollector is null)
        {
            return finding;
        }

        var crossOutcomes = new List<VerificationOutcome>();
        var crossEvidence = new List<EvidenceReference>();
        var crossFinding = finding;
        foreach (var currentClaim in claims)
        {
            crossFinding = await this.VerifyCrossFileClaimAsync(finding, currentClaim, baseContext, pr, verificationContext, ct);
            if (crossFinding.VerificationOutcome is { } currentOutcome)
            {
                crossOutcomes.Add(currentOutcome);
            }

            if (crossFinding.Evidence is { } currentEvidence)
            {
                crossEvidence.Add(currentEvidence);
            }
        }

        var combinedEvidence = crossEvidence.Count == 0
            ? finding.Evidence
            : new EvidenceReference(
                crossEvidence.SelectMany(evidence => evidence.SupportingFindingIds).Distinct(StringComparer.Ordinal).ToArray(),
                crossEvidence.SelectMany(evidence => evidence.SupportingFiles).Distinct(StringComparer.Ordinal).ToArray(),
                crossEvidence.All(evidence => evidence.EvidenceResolutionState == EvidenceReference.ResolvedState) ? EvidenceReference.ResolvedState
                : crossEvidence.Any(evidence => evidence.EvidenceResolutionState != EvidenceReference.MissingState) ? EvidenceReference.PartialState
                : EvidenceReference.MissingState, "independent_claim_verification");
        return WithVerificationOutcome(finding, SelectPrimaryOutcome(crossOutcomes, finding.FindingId), crossOutcomes) with
        {
            Evidence = combinedEvidence
        };
    }

    private async Task<CandidateReviewFinding> VerifyLocalClaimAsync(
        CandidateReviewFinding finding,
        IReadOnlyList<ClaimDescriptor> claims,
        ClaimDescriptor claim,
        ReviewSystemContext baseContext,
        ReviewVerificationContext verificationContext,
        CancellationToken ct)
    {
        var workItems = claims
            .Select(currentClaim => new VerificationWorkItem(
                currentClaim,
                finding.Provenance,
                currentClaim.Stage,
                VerificationWorkItem.AnchorOnlyScope,
                false,
                finding.Evidence)
            {
                RequiresCertaintyCheck = finding.RiskAssessment?.Confidence == FindingConfidence.Certain,
                ProposedConfidence = ReviewFindingConfidence.ProposedConfidence(finding.RiskAssessment),
                SuggestedFix = finding.SuggestedFix,
                ProducedWithRepositoryTools = finding.ProducedWithRepositoryTools,
                Challenge = finding.VerificationChallenge,
            })
            .ToList();

        IReadOnlyList<VerificationOutcome> outcomes;
        try
        {
            outcomes = await this._reviewFindingVerifier!.VerifyAsync(workItems, this._reviewInvariantFacts, verificationContext, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
            {
                await baseContext.ProtocolRecorder.RecordVerificationEventAsync(
                    baseContext.ActiveProtocolId.Value,
                    ReviewProtocolEventNames.VerificationDegraded,
                    JsonSerializer.Serialize(
                        new
                        {
                            findingId = finding.FindingId,
                            stage = ClaimDescriptor.LocalStage,
                            degradedComponent = "local_verification",
                        }),
                    null,
                    ex.Message,
                    ct);
            }

            return WithVerificationOutcome(
                finding,
                VerificationOutcome.DegradedUnresolved(
                    finding.FindingId,
                    VerificationOutcome.DeterministicRulesEvaluator,
                    ReviewFindingGateReasonCodes.VerificationDegraded,
                    $"PR-wide local verification degraded: {ex.Message}",
                    claim.ClaimId));
        }

        if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
        {
            foreach (var localOutcome in outcomes)
            {
                await baseContext.ProtocolRecorder.RecordVerificationEventAsync(
                    baseContext.ActiveProtocolId.Value,
                    ReviewProtocolEventNames.VerificationLocalDecision,
                    JsonSerializer.Serialize(
                        new
                        {
                            findingId = localOutcome.FindingId,
                            claimId = localOutcome.ClaimId,
                        }),
                    JsonSerializer.Serialize(localOutcome, FinalGateJsonOptions),
                    null,
                    ct);
            }
        }

        return WithVerificationOutcome(finding, SelectPrimaryOutcome(outcomes, finding.FindingId), outcomes);
    }

    private async Task<CandidateReviewFinding> VerifyCrossFileClaimAsync(
        CandidateReviewFinding finding,
        ClaimDescriptor claim,
        ReviewSystemContext baseContext,
        PullRequest pr,
        ReviewVerificationContext verificationContext,
        CancellationToken ct)
    {
        var workItem = new VerificationWorkItem(
            claim,
            finding.Provenance,
            claim.Stage,
            VerificationWorkItem.CrossFileScope,
            true,
            finding.Evidence);

        EvidenceBundle evidence;
        try
        {
            evidence = await this._reviewEvidenceCollector!.CollectEvidenceAsync(workItem, baseContext.ReviewTools, pr.SourceBranch, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
            {
                await baseContext.ProtocolRecorder.RecordVerificationEventAsync(
                    baseContext.ActiveProtocolId.Value,
                    ReviewProtocolEventNames.VerificationDegraded,
                    JsonSerializer.Serialize(
                        new
                        {
                            findingId = finding.FindingId,
                            claimId = claim.ClaimId,
                            stage = ClaimDescriptor.PrLevelStage,
                            degradedComponent = "evidence_collection",
                        }),
                    null,
                    ex.Message,
                    ct);
            }

            return WithVerificationOutcome(
                finding,
                VerificationOutcome.DegradedUnresolved(
                    claim,
                    VerificationOutcome.AiMicroVerifierEvaluator,
                    ReviewFindingGateReasonCodes.VerificationDegraded,
                    $"PR-wide evidence collection degraded: {ex.Message}"));
        }

        if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
        {
            await baseContext.ProtocolRecorder.RecordVerificationEventAsync(
                baseContext.ActiveProtocolId.Value,
                ReviewProtocolEventNames.VerificationEvidenceCollected,
                JsonSerializer.Serialize(
                    new
                    {
                        findingId = finding.FindingId,
                        claimId = claim.ClaimId,
                        coverageState = evidence.CoverageState,
                    }),
                JsonSerializer.Serialize(evidence, FinalGateJsonOptions),
                null,
                ct);
        }

        var supportingFiles = evidence.EvidenceItems
            .Select(item => item.SourceId)
            .Where(sourceId => !string.IsNullOrWhiteSpace(sourceId))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var evidenceState = evidence.CoverageState switch
        {
            EvidenceBundle.CompleteCoverage => EvidenceReference.ResolvedState,
            EvidenceBundle.PartialCoverage => EvidenceReference.PartialState,
            _ => EvidenceReference.MissingState,
        };

        var resolvedSupportingFiles = supportingFiles.Length > 0
            ? supportingFiles
            : finding.Evidence?.SupportingFiles ?? supportingFiles;

        var updatedEvidence = finding.Evidence is null
            ? new EvidenceReference([], supportingFiles, evidenceState, "review_context_tools")
            : new EvidenceReference(
                finding.Evidence.SupportingFindingIds,
                resolvedSupportingFiles,
                evidenceState,
                finding.Evidence.EvidenceSource);

        var evidenceBackedWorkItem = new VerificationWorkItem(
            claim,
            finding.Provenance,
            claim.Stage,
            VerificationWorkItem.CrossFileScope,
            true,
            updatedEvidence)
        {
            RequiresCertaintyCheck = finding.RiskAssessment?.Confidence == FindingConfidence.Certain,
            ProposedConfidence = ReviewFindingConfidence.ProposedConfidence(finding.RiskAssessment),
            SuggestedFix = finding.SuggestedFix,
            ProducedWithRepositoryTools = finding.ProducedWithRepositoryTools,
            Challenge = finding.VerificationChallenge,
        };
        var outcome = SelectPrimaryOutcome(
            await this._reviewFindingVerifier!.VerifyAsync([evidenceBackedWorkItem], this._reviewInvariantFacts, verificationContext, ct),
            finding.FindingId);

        if (baseContext.ActiveProtocolId.HasValue && baseContext.ProtocolRecorder is not null)
        {
            await baseContext.ProtocolRecorder.RecordVerificationEventAsync(
                baseContext.ActiveProtocolId.Value,
                ReviewProtocolEventNames.VerificationPrDecision,
                JsonSerializer.Serialize(
                    new
                    {
                        findingId = outcome.FindingId,
                        claimId = outcome.ClaimId,
                    }),
                JsonSerializer.Serialize(outcome, FinalGateJsonOptions),
                null,
                ct);
        }

        return new CandidateReviewFinding(
            finding.FindingId,
            finding.Provenance,
            ReviewFindingClassification.Resolve(finding.Severity, [outcome]),
            finding.Message,
            finding.Category,
            finding.FilePath,
            finding.LineNumber,
            updatedEvidence,
            finding.CandidateSummaryText,
            finding.InvariantCheckContext,
            outcome)
        {
            RiskAssessment = ReviewFindingConfidence.Resolve(finding.RiskAssessment, [outcome]),
            FindingClassification = finding.FindingClassification, SuggestedFix = finding.SuggestedFix,
            ProducedWithRepositoryTools = finding.ProducedWithRepositoryTools, VerificationChallenge = finding.VerificationChallenge
        };
    }

    private List<CandidateReviewFinding> ApplyDeterministicScreening(
        IReadOnlyList<CandidateReviewFinding> findings,
        PullRequest pr,
        ReviewSystemContext baseContext)
    {
        if (findings.Count == 0)
        {
            return [];
        }

        var normalizedFindings = findings
            .Select(finding => NormalizePublicationAnchor(finding, pr))
            .ToList();
        var fallbackFile = pr.ChangedFiles.FirstOrDefault()
                           ?? new ChangedFile("__pr_wide__", ChangeType.Edit, string.Empty, string.Empty);

        var decisions = this.BuildRelevanceDecisions(normalizedFindings, pr, baseContext, fallbackFile);
        HeuristicCommentRelevanceFilter.ApplyDuplicateLocalPattern(decisions);

        return BuildScreenedFindings(normalizedFindings, decisions);
    }

    private List<CommentRelevanceFilterDecision> BuildRelevanceDecisions(
        List<CandidateReviewFinding> normalizedFindings,
        PullRequest pr,
        ReviewSystemContext baseContext,
        ChangedFile fallbackFile)
    {
        var decisions = new List<CommentRelevanceFilterDecision>(normalizedFindings.Count);

        foreach (var finding in normalizedFindings)
        {
            var comment = new ReviewComment(finding.FilePath, finding.LineNumber, finding.Severity, finding.Message)
                { RiskAssessment = finding.RiskAssessment, FindingClassification = finding.FindingClassification, SuggestedFix = finding.SuggestedFix };
            var hardGuardDecision = EvaluateDeterministicHardGuards(comment);
            if (hardGuardDecision is not null)
            {
                decisions.Add(hardGuardDecision);
                continue;
            }

            IReadOnlyList<ClaimDescriptor> screeningClaims = [];
            if (this._reviewClaimExtractor is not null)
            {
                try
                {
                    screeningClaims = this._reviewClaimExtractor.ExtractClaims(finding);
                }
                catch
                {
                    screeningClaims = [];
                }
            }

            var requestFile = ResolveRequestFile(finding, pr, fallbackFile);
            var request = new CommentRelevanceFilterRequest(
                Guid.Empty,
                null,
                "pr-wide-deterministic",
                requestFile.Path,
                requestFile,
                pr,
                [comment],
                baseContext,
                baseContext.ActiveProtocolId);
            decisions.Add(EvaluatePrWideCommentRelevance(request, finding, comment, screeningClaims));
        }

        return decisions;
    }

    private static List<CandidateReviewFinding> BuildScreenedFindings(
        List<CandidateReviewFinding> normalizedFindings,
        List<CommentRelevanceFilterDecision> decisions)
    {
        var screenedFindings = new List<CandidateReviewFinding>(normalizedFindings.Count);
        for (var index = 0; index < normalizedFindings.Count; index++)
        {
            var finding = normalizedFindings[index];
            var decision = decisions[index];
            if (decision.IsKeep)
            {
                screenedFindings.Add(finding);
                continue;
            }

            // Verifiability objections ("this cannot be confirmed from the comment text alone") are not
            // grounds to drop a finding before the tool-equipped verifier has examined it. When those are
            // the only objections, route the finding onward to verification instead of terminating it here:
            // the verifier can open the anchor file and either confirm the finding or conservatively
            // withhold it. Quality objections (hedging, summary-only, wrong anchor, non-actionable,
            // duplicate) stay terminal, because verification cannot rehabilitate them.
            if (decision.ReasonCodes.Count > 0 && decision.ReasonCodes.All(IsVerifiabilityReasonCode))
            {
                screenedFindings.Add(finding);
                continue;
            }

            var recommendedDisposition = decision.ReasonCodes.Count == 1 &&
                                         string.Equals(decision.ReasonCodes[0], CommentRelevanceReasonCodes.SummaryLevelOnly, StringComparison.Ordinal)
                ? FinalGateDecision.SummaryOnlyDisposition
                : FinalGateDecision.DropDisposition;

            screenedFindings.Add(
                WithVerificationOutcome(
                    finding,
                    new VerificationOutcome(
                        $"{finding.FindingId}:claim:screening",
                        finding.FindingId,
                        VerificationOutcome.NotApplicableKind,
                        recommendedDisposition,
                        decision.ReasonCodes,
                        [],
                        VerificationOutcome.NoEvidence,
                        recommendedDisposition == FinalGateDecision.SummaryOnlyDisposition
                            ? "Candidate was retained only as summary context after deterministic PR-wide screening."
                            : "Candidate was dropped by deterministic PR-wide screening before deeper verification.",
                        VerificationOutcome.DeterministicRulesEvaluator,
                        false)));
        }

        return screenedFindings;
    }

    private static CommentRelevanceFilterDecision? EvaluateDeterministicHardGuards(ReviewComment comment)
    {
        // No phrase-based hedge or vague guard runs here. The info-severity guard is based on the severity value and
        // remains.
        var result = new ReviewResult(string.Empty, [comment]);
        if (ReviewCommentProcessing.StripInfoComments(result).Comments.Count == 0)
        {
            return new CommentRelevanceFilterDecision(
                CommentRelevanceFilterDecision.DiscardDecision,
                comment,
                [CommentRelevanceReasonCodes.InfoSeverityNonActionable],
                CommentRelevanceFilterDecision.DeterministicScreeningSource);
        }

        return null;
    }

    private static CommentRelevanceFilterDecision EvaluatePrWideCommentRelevance(
        CommentRelevanceFilterRequest request,
        CandidateReviewFinding finding,
        ReviewComment comment,
        IReadOnlyList<ClaimDescriptor> claims)
    {
        var decision = HeuristicCommentRelevanceFilter.EvaluateComment(request, comment, false);
        if (decision.IsKeep)
        {
            return decision;
        }

        var adaptedReasonCodes = decision.ReasonCodes
            .Where(code => !ShouldIgnoreRelevanceReason(finding, claims, code))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (adaptedReasonCodes.Length == 0)
        {
            return new CommentRelevanceFilterDecision(
                CommentRelevanceFilterDecision.KeepDecision,
                comment,
                [],
                CommentRelevanceFilterDecision.DeterministicScreeningSource);
        }

        return new CommentRelevanceFilterDecision(
            decision.Decision,
            comment,
            adaptedReasonCodes,
            decision.DecisionSource);
    }

    // Reason codes that express only "this cannot be verified from the comment text alone" rather than a
    // quality defect. A finding whose sole objections are these is routed to the tool-equipped verifier
    // instead of being dropped by deterministic screening.
    private static bool IsVerifiabilityReasonCode(string reasonCode)
    {
        return reasonCode is CommentRelevanceReasonCodes.UnverifiableCrossFileClaim
            or CommentRelevanceReasonCodes.MissingConcreteObservable;
    }

    private static bool ShouldIgnoreRelevanceReason(CandidateReviewFinding finding, IReadOnlyList<ClaimDescriptor> claims, string reasonCode)
    {
        var isCrossFileCandidate = string.Equals(finding.Category, CandidateReviewFinding.CrossCuttingCategory, StringComparison.Ordinal)
                                   || finding.Evidence?.SupportingFiles.Count > 1;
        if (isCrossFileCandidate)
        {
            return reasonCode is CommentRelevanceReasonCodes.UnverifiableCrossFileClaim
                or CommentRelevanceReasonCodes.MissingConcreteObservable
                or CommentRelevanceReasonCodes.SeverityOverstated;
        }

        var hasDeterministicLocalClaim = claims.Any(claim =>
            string.Equals(claim.Stage, ClaimDescriptor.LocalStage, StringComparison.Ordinal)
            && string.Equals(claim.VerificationMode, ClaimDescriptor.DeterministicOnlyMode, StringComparison.Ordinal));
        return hasDeterministicLocalClaim
               && string.Equals(reasonCode, CommentRelevanceReasonCodes.HedgingLanguage, StringComparison.Ordinal);
    }

    // Deterministically classifies a synthesized candidate's nominated (file, line) anchor against the pull
    // request's changed-line ranges so the classification survives conversion. A candidate with no file path
    // carries no relation; the lookup is keyed by normalized path so an AI-emitted path still matches.
    private static ChangedLineRelation? ClassifyCandidateScope(
        PrWideCandidateFinding candidate,
        IReadOnlyDictionary<string, IReadOnlyList<(int Start, int End)>> changedRanges)
    {
        return candidate.FilePath is null
            ? null
            : ReviewDiffProcessor.ClassifyChangedLineRelation(
                candidate.LineNumber,
                changedRanges.TryGetValue(ReviewDiffProcessor.NormalizeReviewPath(candidate.FilePath), out var ranges) ? ranges : null);
    }

    private static CandidateReviewFinding NormalizePublicationAnchor(CandidateReviewFinding finding, PullRequest pr)
    {
        if (string.IsNullOrWhiteSpace(finding.FilePath) || finding.LineNumber is null || finding.LineNumber.Value < 1)
        {
            return finding;
        }

        var changedFile = pr.ChangedFiles.FirstOrDefault(file => string.Equals(file.Path, finding.FilePath, StringComparison.OrdinalIgnoreCase));
        if (changedFile is null)
        {
            return WithPublicationAnchor(finding, null, null);
        }

        var totalLines = CountLines(changedFile.FullContent);
        return ShouldStripAnchor(finding.LineNumber.Value, totalLines)
            ? WithPublicationAnchor(finding, null, null)
            : finding;
    }

    private static bool ShouldStripAnchor(int lineNumber, int totalLines)
    {
        return totalLines > 0 && lineNumber > totalLines;
    }

    private static ChangedFile ResolveRequestFile(CandidateReviewFinding finding, PullRequest pr, ChangedFile fallbackFile)
    {
        if (!string.IsNullOrWhiteSpace(finding.FilePath))
        {
            var matched = pr.ChangedFiles.FirstOrDefault(file => string.Equals(file.Path, finding.FilePath, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return matched;
            }
        }

        return fallbackFile;
    }

    private static int CountLines(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return 0;
        }

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        return normalized.Split('\n').Length;
    }

    private static CandidateReviewFinding WithPublicationAnchor(CandidateReviewFinding finding, string? filePath, int? lineNumber)
    {
        return new CandidateReviewFinding(
            finding.FindingId,
            finding.Provenance,
            finding.Severity,
            finding.Message,
            finding.Category,
            filePath,
            lineNumber,
            finding.Evidence,
            finding.CandidateSummaryText,
            finding.InvariantCheckContext,
            finding.VerificationOutcome,
            finding.ScopeRelation)
        {
            RiskAssessment = finding.RiskAssessment, FindingClassification = finding.FindingClassification, SuggestedFix = finding.SuggestedFix,
            ReadGrounding = finding.ReadGrounding,
            MergedFinding = finding.MergedFinding,
            ProducedWithRepositoryTools = finding.ProducedWithRepositoryTools,
            VerificationChallenge = finding.VerificationChallenge,
        };
    }

    private static CandidateReviewFinding WithVerificationOutcome(
        CandidateReviewFinding finding, VerificationOutcome outcome,
        IReadOnlyList<VerificationOutcome>? allOutcomes = null)
    {
        return new CandidateReviewFinding(
            finding.FindingId,
            finding.Provenance,
            ReviewFindingClassification.Resolve(finding.Severity, allOutcomes ?? [outcome]),
            finding.Message,
            finding.Category,
            finding.FilePath,
            finding.LineNumber,
            finding.Evidence,
            finding.CandidateSummaryText,
            finding.InvariantCheckContext,
            outcome,
            finding.ScopeRelation)
        {
            RiskAssessment = ReviewFindingConfidence.Resolve(finding.RiskAssessment, allOutcomes ?? [outcome]),
            FindingClassification = finding.FindingClassification, SuggestedFix = finding.SuggestedFix,
            ProducedWithRepositoryTools = finding.ProducedWithRepositoryTools,
            VerificationChallenge = finding.VerificationChallenge,
            ReadGrounding = finding.ReadGrounding,
            MergedFinding = finding.MergedFinding,
        };
    }

    private static VerificationOutcome CreateNoClaimsVerificationOutcome(CandidateReviewFinding finding)
    {
        var isCrossFileCandidate = string.Equals(finding.Category, CandidateReviewFinding.CrossCuttingCategory, StringComparison.Ordinal)
                                   || finding.Evidence?.SupportingFiles.Count > 1;
        var reasonCode = isCrossFileCandidate
            ? ReviewFindingGateReasonCodes.MissingMultiFileEvidence
            : ReviewFindingGateReasonCodes.MissingVerifiedClaimSupport;
        var evidenceSummary = isCrossFileCandidate
            ? "PR-wide claim extraction produced no verifiable claim descriptors, so the finding was retained only as summary context."
            : "Claim extraction produced no verifiable claim descriptors, so the finding could not be published without bounded verification support.";

        return new VerificationOutcome(
            $"{finding.FindingId}:claim:none",
            finding.FindingId,
            VerificationOutcome.NonVerifiableKind,
            FinalGateDecision.SummaryOnlyDisposition,
            [reasonCode],
            [],
            VerificationOutcome.NoEvidence,
            evidenceSummary,
            VerificationOutcome.DeterministicRulesEvaluator,
            false);
    }

    private static VerificationOutcome SelectPrimaryOutcome(IReadOnlyList<VerificationOutcome> outcomes, string findingId)
    {
        ArgumentNullException.ThrowIfNull(outcomes);

        return outcomes.FirstOrDefault(outcome => outcome.BlocksPublication)
               ?? outcomes.FirstOrDefault(outcome => string.Equals(
                   outcome.RecommendedDisposition, FinalGateDecision.SummaryOnlyDisposition, StringComparison.Ordinal))
               ?? outcomes.FirstOrDefault()
               ?? VerificationOutcome.DegradedUnresolved(
                   findingId,
                   VerificationOutcome.DeterministicRulesEvaluator,
                   ReviewFindingGateReasonCodes.VerificationDegraded,
                   "PR-wide local verification returned no outcomes.");
    }

    private static string DetermineVerificationStage(CandidateReviewFinding finding)
    {
        return string.Equals(finding.Category, CandidateReviewFinding.CrossCuttingCategory, StringComparison.Ordinal)
               || finding.Evidence?.SupportingFiles.Count > 1
            ? ClaimDescriptor.PrLevelStage
            : ClaimDescriptor.LocalStage;
    }

    private async Task RecordFinalGateProtocolAsync(
        IProtocolRecorder protocolRecorder,
        Guid protocolId,
        IReadOnlyList<CandidateReviewFinding> findings,
        IReadOnlyList<FinalGateDecision> decisions,
        SummaryReconciliationResult reconciliation,
        CancellationToken ct)
    {
        var summary = RecordedFinalGateSummary.FromFindingsAndDecisions(findings, decisions, reconciliation);
        var summaryJson = JsonSerializer.Serialize(summary, FinalGateJsonOptions);
        var includedInFinalSummary = reconciliation.SummaryOnlyFindingIds.ToHashSet(StringComparer.Ordinal);

        await protocolRecorder.RecordReviewFindingGateEventAsync(
            protocolId,
            ReviewProtocolEventNames.ReviewFindingGateSummary,
            summaryJson,
            summaryJson,
            null,
            ct);

        var findingsById = findings.ToDictionary(finding => finding.FindingId, StringComparer.Ordinal);
        foreach (var decision in decisions)
        {
            if (!findingsById.TryGetValue(decision.FindingId, out var finding))
            {
                continue;
            }

            var recordedDecision = decision.ToRecordedDecision(
                finding,
                includedInFinalSummary.Contains(decision.FindingId));
            await protocolRecorder.RecordReviewFindingGateEventAsync(
                protocolId,
                ReviewProtocolEventNames.ReviewFindingGateDecision,
                summaryJson,
                JsonSerializer.Serialize(recordedDecision, FinalGateJsonOptions),
                null,
                ct);
        }
    }

    private static IReadOnlyList<ReviewComment> MaterializePublishedComments(
        IReadOnlyList<CandidateReviewFinding> candidateFindings,
        IReadOnlyList<FinalGateDecision> decisions)
    {
        var decisionsById = decisions.ToDictionary(decision => decision.FindingId, StringComparer.Ordinal);
        return candidateFindings
            .Where(finding => decisionsById.TryGetValue(finding.FindingId, out var decision)
                              && string.Equals(decision.Disposition, FinalGateDecision.PublishDisposition, StringComparison.Ordinal))
            .Select(finding => new ReviewComment(finding.FilePath, finding.LineNumber, finding.Severity, finding.Message)
            {
                RiskAssessment = ReviewFindingConfidence.Resolve(finding.RiskAssessment, []), FindingClassification = finding.FindingClassification,
                SuggestedFix = finding.SuggestedFix, ProducedWithRepositoryTools = finding.ProducedWithRepositoryTools
            })
            .ToList();
    }

    private async Task RecordStageEventAsync(
        ReviewSystemContext baseContext,
        string eventName,
        object details,
        object output,
        CancellationToken ct)
    {
        if (!baseContext.ActiveProtocolId.HasValue || baseContext.ProtocolRecorder is null)
        {
            return;
        }

        await baseContext.ProtocolRecorder.RecordPrWideStageEventAsync(
            baseContext.ActiveProtocolId.Value,
            eventName,
            JsonSerializer.Serialize(details),
            JsonSerializer.Serialize(output),
            null,
            ct);
    }

    private static ReviewSystemContext CloneContext(
        ReviewSystemContext source,
        Guid? activeProtocolId,
        IProtocolRecorder? protocolRecorder)
    {
        var clone = source.CloneForPass();
        clone.ActiveProtocolId = activeProtocolId;
        clone.ProtocolRecorder = protocolRecorder;
        return clone;
    }

    private static string BuildConcern(string filePath)
    {
        if (filePath.Contains("Program", StringComparison.OrdinalIgnoreCase) ||
            filePath.Contains("Registration", StringComparison.OrdinalIgnoreCase))
        {
            return "Check composition-root and dependency registration changes.";
        }

        if (filePath.Contains("test", StringComparison.OrdinalIgnoreCase))
        {
            return "Check whether tests cover the behavioral contract changes.";
        }

        return $"Check behavioral impact around {filePath}.";
    }

    private static int ScoreFilePriority(string filePath, PullRequest pr)
    {
        var file = pr.ChangedFiles.FirstOrDefault(changed => string.Equals(changed.Path, filePath, StringComparison.Ordinal));
        var diff = file?.UnifiedDiff ?? string.Empty;

        var score = 0;
        if (filePath.Contains("Program", StringComparison.OrdinalIgnoreCase) ||
            filePath.Contains("Registration", StringComparison.OrdinalIgnoreCase) ||
            filePath.Contains("Startup", StringComparison.OrdinalIgnoreCase))
        {
            score += 100;
        }

        if (filePath.Contains("test", StringComparison.OrdinalIgnoreCase))
        {
            score += 50;
        }

        if (diff.Contains("critical", StringComparison.OrdinalIgnoreCase) || diff.Contains("Add", StringComparison.OrdinalIgnoreCase))
        {
            score += 25;
        }

        return score;
    }

    private static bool IsInlineComment(ReviewComment comment)
    {
        return !string.IsNullOrWhiteSpace(comment.FilePath) && comment.LineNumber is > 0;
    }

    private static string? CreateSummaryPreview(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return null;
        }

        return summary.Length <= 200
            ? summary
            : summary[..200];
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "PR-wide Stage A/B/C artifacts recorded for job {JobId}")]
    private static partial void LogArtifactsRecorded(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to open PR-wide protocol pass for job {JobId}")]
    private static partial void LogProtocolBeginFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "PR-wide {Stage} stage fell back to deterministic artifacts for job {JobId}: {Reason}")]
    private static partial void LogStageFallback(ILogger logger, string stage, Guid jobId, string reason);
}
