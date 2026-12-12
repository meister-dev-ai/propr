// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.AI;

/// <summary>
///     Agentic AI review implementation that supports tool calls during the review loop.
///     Wraps an <see cref="IChatClient" /> and drives a multi-turn conversation until
///     the AI signals completion or the iteration limit is reached.
/// </summary>
internal sealed partial class ToolAwareAiReviewCore(
    IChatClient? chatClient,
    IOptions<AiReviewOptions> options,
    ILogger<ToolAwareAiReviewCore> logger,
    IManagedReviewSessionTransportFactory? managedSessionTransportFactory = null) : IAiReviewCore
{
    /// <summary>
    ///     Severity vocabulary permitted for review comments. Must stay in lock-step with the
    ///     Schema line of the shared system-prompt template (a test pins the two together).
    ///     "info" is the surface-level consistency nit tier; whether info comments are published
    ///     is governed solely by the client's minimum-severity-to-post setting.
    /// </summary>
    internal const string CommentSeverityVocabulary = "\"warning\"|\"error\"|\"suggestion\"|\"info\"";

    private static readonly ActivitySource ActivitySource = new("MeisterProPR.ReviewLoop");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <inheritdoc />
    public async Task<ReviewResult> ReviewAsync(
        PullRequest pullRequest,
        ReviewSystemContext systemContext,
        CancellationToken cancellationToken = default)
    {
        var opts = options.Value;
        var state = new ReviewLoopState
        {
            RetainToolEvidence = opts.EnableRetainedToolEvidence,
            MaxRetainedEvidenceEntries = opts.MaxRetainedToolEvidenceEntries,
            MaxRetainedEvidenceChars = opts.MaxRetainedToolEvidenceChars,
        };

        await this.BuildInitialMessagesAsync(state, pullRequest, systemContext, cancellationToken);

        var setup = await this.BuildTransportSetupAsync(state, systemContext, opts, cancellationToken);
        if (setup.SkippedReview is not null)
        {
            return setup.SkippedReview;
        }

        var effectiveMaxIterations = this.ResolveEffectiveMaxIterations(systemContext, opts, pullRequest);
        var effectiveClient = this.ResolveEffectiveChatClient(systemContext);

        var getResponse = this.BuildGetResponseDelegate(state, systemContext, setup, effectiveClient, cancellationToken);

        using var activity = ActivitySource.StartActivity("ReviewLoop");
        activity?.SetTag("pr.id", pullRequest.PullRequestId);
        activity?.SetTag("pr.iteration", pullRequest.IterationId);

        LogReviewLoopStarted(logger, pullRequest.PullRequestId, pullRequest.IterationId, effectiveMaxIterations);

        try
        {
            var lastTextResponse = await RunReviewLoopAsync(
                state,
                systemContext,
                setup,
                effectiveClient,
                effectiveMaxIterations,
                getResponse,
                pullRequest.PullRequestId,
                opts,
                cancellationToken);

            lastTextResponse = await this.RepairFinalResponseIfNeededAsync(
                effectiveClient,
                setup.ManagedSessionTransport,
                state,
                setup.ChatOptions,
                setup.EffectiveModelId,
                systemContext,
                pullRequest.PullRequestId,
                lastTextResponse,
                cancellationToken);

            activity?.SetTag("loop.iterations", state.Iteration);
            activity?.SetTag("loop.tool_calls", state.ToolCallCount);

            LogReviewLoopFinished(logger, pullRequest.PullRequestId, state.Iteration, state.ToolCallCount);

            state.MarkCompleted();
            systemContext.ReviewSession = state.Session;
            systemContext.LoopMetrics = BuildLoopMetrics(state);
            systemContext.ReviewerFileReads = ToReviewerFileReads(state.FileReads);

            var groupPaths = systemContext.ReviewGroupLabel is not null
                ? new ReviewGroupFindingPaths(pullRequest.ChangedFiles, pullRequest.AllPrFileSummaries)
                : null;
            return ParseReviewResult(lastTextResponse, state.FileReads, systemContext.FindingTypeVocabulary, groupPaths);
        }
        catch (ReviewGroupContextBudgetExceededException ex)
        {
            return new ReviewResult(ex.Message, []) { GenerationDisposition = ModelGenerationDisposition.Skipped };
        }
        finally
        {
            // Ensure metrics are always captured so callers can record accurate stats even on failure.
            if (systemContext.ReviewSession is not { Status: AgentReviewSessionStatus.Completed })
            {
                state.MarkFailed();
                systemContext.ReviewSession = state.Session;
            }

            systemContext.LoopMetrics ??= BuildLoopMetrics(state);
        }
    }

    private async Task BuildInitialMessagesAsync(
        ReviewLoopState state,
        PullRequest pullRequest,
        ReviewSystemContext systemContext,
        CancellationToken cancellationToken)
    {
        var isGroup = systemContext.ReviewGroupLabel is not null;
        if (isGroup)
        {
            state.Messages.AddRange(ReviewGroupPrompt.BuildMessages(pullRequest, systemContext));
        }
        else if (systemContext.PerFileHint is { } hint)
        {
            // Per-file review path: two System messages, the global persona (S1) and the per-file context (S2). Both stay
            // first and byte-stable on every iteration so the whole S1+S2 prefix remains eligible for the
            // provider's automatic prefix caching (a stable cached prefix is cheaper than re-sending a shorter one).
            state.Messages.Add(new ChatMessage(ChatRole.System, ReviewPrompts.BuildGlobalSystemPrompt(systemContext)));
            state.Messages.Add(
                new ChatMessage(
                    ChatRole.System,
                    ReviewPrompts.BuildPerFileContextPrompt(
                        systemContext,
                        hint.FilePath,
                        hint.FileIndex,
                        hint.TotalFiles)));
            var userMessage = pullRequest.ChangedFiles.Count == 1
                ? ReviewPrompts.BuildPerFileUserMessage(
                    pullRequest.ChangedFiles[0],
                    hint.FileIndex,
                    hint.TotalFiles,
                    hint.AllChangedFileSummaries,
                    pullRequest.ExistingThreads ?? [],
                    pullRequest.Title,
                    pullRequest.SourceBranch,
                    pullRequest.TargetBranch,
                    systemContext)
                : ReviewPrompts.BuildUserMessage(pullRequest);
            state.Messages.Add(new ChatMessage(ChatRole.User, userMessage));
        }
        else
        {
            // Whole-PR review path (default)
            state.Messages.Add(new ChatMessage(ChatRole.System, ReviewPrompts.BuildSystemPrompt(systemContext)));
            state.Messages.Add(new ChatMessage(ChatRole.User, ReviewPrompts.BuildUserMessage(pullRequest)));
        }

        // The durable baseline is snapshotted only once the diff is in place. It carries the change under review
        // (and the source-branch hint the tools need), so every later turn still knows what changed after
        // compaction rebuilds the transcript from this baseline. Snapshotting before this point left the agent
        // reviewing the file without its diff from the first tool round onwards. The message is byte-stable, so
        // it stays inside the cacheable prefix.
        state.SetPersistentMessages(state.Messages);

        if (isGroup || systemContext.PerFileHint is not null)
        {
            await PromptStageEvidenceRecorder.RecordAsync(
                systemContext,
                PromptStageKeys.GlobalSystem,
                state.Messages[0].Text,
                null,
                cancellationToken);

            await PromptStageEvidenceRecorder.RecordAsync(
                systemContext,
                PromptStageKeys.PerFileContextSystem,
                state.Messages[1].Text,
                null,
                cancellationToken);

            await PromptStageEvidenceRecorder.RecordAsync(
                systemContext,
                PromptStageKeys.PerFileUser,
                null,
                state.Messages[^1].Text,
                cancellationToken);
        }
    }

    private async Task<TransportSetup> BuildTransportSetupAsync(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        AiReviewOptions opts,
        CancellationToken cancellationToken)
    {
        var rawTools = BuildTools(
            systemContext.ReviewTools,
            options.Value.EnableStructuralReferenceTools,
            systemContext.IncludeLinkedItemsInContext && options.Value.EnableLinkedItemTools,
            state.RecordFileRead,
            cancellationToken);
        var effectiveModelId = systemContext.ModelId ?? opts.ModelId;
        var usesManagedSessionTransport = ShouldUseAgentFrameworkManagedSession(systemContext);
        List<AIFunction> transportTools = usesManagedSessionTransport
            ? this.WrapToolsForManagedSession(rawTools, state, systemContext, opts.MaxToolResultReplayCharacters, cancellationToken)
            : [.. rawTools.OfType<AIFunction>()];
        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = ResolveMaxOutputTokens(opts, systemContext.PerFileHint?.ComplexityTier),
            ModelId = effectiveModelId,
            Temperature = systemContext.Temperature,
            Tools = transportTools.Count > 0 ? [.. transportTools] : null,
        }.ApplyReasoning(
            systemContext.CapturesReasoning(opts),
            systemContext.ActiveReasoningLevel,
            systemContext.RuntimeCapabilities.ReasoningLevels,
            systemContext.RuntimeCapabilities.PrefersResponsesApi);

        // Pre-flight context-window budgeting: estimate the assembled payload against the model's context
        // window and degrade to diff-only, or skip, rather than send the provider a context that is too large.
        var reservedOutputTokens = chatOptions.MaxOutputTokens ?? 0;
        var maxContextTokens = ReviewContextBudget.ResolveMaxContextTokens(systemContext.MaxContextTokens);
        var inputBudget = systemContext.ReviewGroupLabel is not null
            ? ReviewGroupPrompt.ResolveInputBudget(systemContext, reservedOutputTokens)
            : ReviewContextBudget.ComputeInputBudget(maxContextTokens, reservedOutputTokens);
        var budgetTokenizer = systemContext.TokenizerName;
        var budgetFileLabel = systemContext.ReviewGroupLabel ?? systemContext.PerFileHint?.FilePath ?? "whole-pr";

        // Hand the resolved budget to the loop state so replay compaction can size the transcript against it
        // instead of firing after every tool round regardless of how small the transcript still is.
        state.InputBudgetTokens = inputBudget;
        state.TokenizerName = budgetTokenizer;

        var preflight = systemContext.ReviewGroupLabel is not null
            ? ReviewGroupPrompt.Classify(state.Messages, systemContext, inputBudget, maxContextTokens)
            : ReviewContextBudget.ClassifyInitialPayload(state.Messages, budgetTokenizer, inputBudget, maxContextTokens);
        var skipped = await this.HandlePreflightSkipAsync(
            preflight,
            systemContext,
            budgetFileLabel,
            inputBudget,
            cancellationToken);
        if (skipped is not null)
        {
            return new TransportSetup(default!, default!, default!, default!, default!, skipped);
        }

        // Recorded once the pass is certain to call the model, because a file skipped for its size sends nothing.
        await ReviewReasoningTrace.RecordAsync(systemContext, cancellationToken);

        if (preflight.Classification == ContextBudgetClassification.DegradedDiffOnly)
        {
            DegradeToDiffOnly(state, systemContext, budgetTokenizer, inputBudget);
            systemContext.ContextBudgetOutcome = ReviewContextBudgetOutcome.DegradedDiffOnly;
            LogContextBudgetFileDegraded(logger, budgetFileLabel, preflight.EstimatedInputTokens, inputBudget);
            await this.RecordContextBudgetEventAsync(
                systemContext,
                ReviewProtocolEventNames.ContextBudgetFileDegraded,
                BuildContextBudgetDetails(budgetFileLabel, preflight),
                cancellationToken);
        }

        state.InitializeSession(ResolveInitialSessionMode(systemContext));
        systemContext.ReviewSession = state.Session;

        var managedSessionTransport = usesManagedSessionTransport
            ? (managedSessionTransportFactory ?? new ManagedReviewSessionTransportFactory()).Create(ResolveEffectiveChatClient(systemContext), transportTools)
            : null;

        return new TransportSetup(
            rawTools,
            [.. transportTools],
            chatOptions,
            effectiveModelId,
            managedSessionTransport,
            null);
    }

    private async Task<ReviewResult?> HandlePreflightSkipAsync(
        ContextBudgetPreflight preflight,
        ReviewSystemContext systemContext,
        string budgetFileLabel,
        int inputBudget,
        CancellationToken cancellationToken)
    {
        if (preflight.Classification != ContextBudgetClassification.Skipped)
        {
            return null;
        }

        systemContext.ContextBudgetOutcome = ReviewContextBudgetOutcome.Skipped;
        LogContextBudgetFileSkipped(logger, budgetFileLabel, preflight.EstimatedInputTokens, inputBudget);
        await this.RecordContextBudgetEventAsync(
            systemContext,
            ReviewProtocolEventNames.ContextBudgetFileSkipped,
            BuildContextBudgetDetails(budgetFileLabel, preflight),
            cancellationToken);
        var summary = systemContext.ReviewGroupLabel is not null
            ? $"{budgetFileLabel} exceeded the {inputBudget}-token input budget (estimated {preflight.EstimatedInputTokens} input tokens)."
            : $"Skipped: '{budgetFileLabel}' exceeds the model context window " +
              $"(~{preflight.EstimatedInputTokens} input tokens over the {inputBudget}-token budget). The file was not reviewed.";
        return new ReviewResult(summary, []) { GenerationDisposition = ModelGenerationDisposition.Skipped };
    }

    private int ResolveEffectiveMaxIterations(
        ReviewSystemContext systemContext,
        AiReviewOptions opts,
        PullRequest pullRequest)
    {
        // T037: per-file override wins over the global option
        var effectiveMaxIterations = systemContext.PerFileHint?.MaxIterationsOverride ?? opts.MaxIterations;
        if (systemContext.PerFileHint?.MaxIterationsOverride is { } overrideVal)
        {
            LogMaxIterationsOverride(
                logger,
                overrideVal,
                systemContext.ReviewGroupLabel ?? systemContext.PerFileHint.FilePath,
                pullRequest.PullRequestId);
        }

        return effectiveMaxIterations;
    }

    private IChatClient ResolveEffectiveChatClient(ReviewSystemContext systemContext)
    {
        // T044: use tier-specific client when configured; fall back to injected default
        return systemContext.TierChatClient ?? chatClient
            ?? throw new InvalidOperationException("No chat client available for review execution.");
    }

    private Func<IEnumerable<ChatMessage>, ChatOptions, Task<ChatResponse>> BuildGetResponseDelegate(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        TransportSetup setup,
        IChatClient effectiveClient,
        CancellationToken cancellationToken)
    {
        return async (messages, responseOptions) =>
        {
            // Choke point for every provider call in the loop: trim accumulated tool-result history to fit the
            // input budget before sending, so a growing transcript never overflows the model context window.
            var toSend = await this.ApplyPerTurnContextBudgetAsync(
                messages as IReadOnlyList<ChatMessage> ?? messages.ToList(),
                systemContext,
                state.TokenizerName,
                state.InputBudgetTokens,
                state.Iteration,
                cancellationToken);
            return await (ShouldUseAgentFrameworkManagedSession(state, systemContext, setup.ManagedSessionTransport)
                ? setup.ManagedSessionTransport!.GetResponseAsync(toSend, responseOptions, cancellationToken)
                : effectiveClient.GetResponseAsync(toSend, responseOptions, cancellationToken));
        };
    }

    private async Task<string> RunReviewLoopAsync(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        TransportSetup setup,
        IChatClient effectiveClient,
        int effectiveMaxIterations,
        Func<IEnumerable<ChatMessage>, ChatOptions, Task<ChatResponse>> getResponse,
        int pullRequestId,
        AiReviewOptions opts,
        CancellationToken cancellationToken)
    {
        var seenAssistantTurns = new HashSet<string>(StringComparer.Ordinal);

        while (state.Iteration <= effectiveMaxIterations)
        {
            LogIterationStarted(logger, state.Iteration, effectiveMaxIterations);

            ApplySessionModeToOptions(setup.ChatOptions, state);
            var messagesToSend = BuildMessagesForCurrentTurn(state);

            var response = await ExecuteSingleTurnAsync(
                state,
                systemContext,
                setup,
                effectiveClient,
                messagesToSend,
                setup.ChatOptions,
                getResponse,
                cancellationToken);

            // Sampled after the turn rather than before it, because the downgrade path can rebuild the
            // message list inside ExecuteSingleTurnAsync and what the protocol has to show is what actually
            // reached the model. Tool result messages carry FunctionResultContent instead of .Text, so
            // GetInputSample serialises them explicitly.
            var inputSample = GetInputSample(messagesToSend);
            var systemPrompt = GetSystemPrompt(messagesToSend);

            var turnOutcome = await ProcessTurnResponseAsync(
                state,
                systemContext,
                setup,
                response,
                inputSample,
                systemPrompt,
                messagesToSend,
                seenAssistantTurns,
                pullRequestId,
                opts,
                cancellationToken);

            if (turnOutcome == TurnOutcome.TerminateLoop || turnOutcome == TurnOutcome.RepeatedTurn)
            {
                break;
            }

            // Both the tool-call branch and the "still investigating" branch (low confidence, no loop_complete) // NOSONAR
            // need to advance the iteration counter so the while condition eventually fires. The pre-refactor
            // shape bumped the iteration at the end of the while body; restoring that here keeps a stuck
            // "still investigating" response from spinning the loop forever at the same iteration and
            // growing messages, turn history, and confidence snapshots without bound.
            state.Iteration++;
        }

        var lastTextResponse = state.LastTextResponse ?? "";
        if (string.IsNullOrWhiteSpace(lastTextResponse))
        {
            lastTextResponse = await RunForcedFinalTurnAsync(
                state,
                systemContext,
                setup,
                effectiveClient,
                getResponse,
                pullRequestId,
                opts,
                cancellationToken);
        }

        return lastTextResponse;
    }

    private async Task<ChatResponse> ExecuteSingleTurnAsync(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        TransportSetup setup,
        IChatClient effectiveClient,
        IList<ChatMessage> messagesToSend,
        ChatOptions chatOptions,
        Func<IEnumerable<ChatMessage>, ChatOptions, Task<ChatResponse>> getResponse,
        CancellationToken cancellationToken)
    {
        try
        {
            return await getResponse(messagesToSend, chatOptions);
        }
        catch (Exception ex) when (this.TryDowngradeProviderManagedSession(state, systemContext, ex))
        {
            ApplySessionModeToOptions(chatOptions, state);
            messagesToSend = BuildMessagesForCurrentTurn(state);
            return await getResponse(messagesToSend, chatOptions);
        }
    }

    private async Task<TurnOutcome> ProcessTurnResponseAsync(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        TransportSetup setup,
        ChatResponse response,
        string? inputSample,
        string? systemPrompt,
        IList<ChatMessage> messagesToSend,
        HashSet<string> seenAssistantTurns,
        int pullRequestId,
        AiReviewOptions opts,
        CancellationToken cancellationToken)
    {
        AppendResponseToState(state, response);
        var responseMessage = response.Messages.Last();

        var usage = AiTokenUsageExtractor.FromResponse(response);
        var inputTokens = response.Usage?.InputTokenCount;
        var outputTokens = response.Usage?.OutputTokenCount;
        var cachedInputTokens = response.Usage?.CachedInputTokenCount;
        state.AccumulateTokens(usage);
        state.UpdateContinuationHandle(CreateContinuationHandle(response, state), response.ContinuationToken);
        state.RecordTurn(
            state.Session.Mode == AgentReviewSessionMode.StatelessReplay
                ? ReviewTurnContextStrategy.FullContext
                : ReviewTurnContextStrategy.DeltaContext,
            inputSample,
            inputTokens,
            outputTokens);
        systemContext.ReviewSession = state.Session;

        await this.RecordTurnProtocolEventsAsync(
            systemContext,
            state,
            responseMessage,
            usage,
            inputTokens,
            outputTokens,
            cachedInputTokens,
            inputSample,
            systemPrompt,
            messagesToSend,
            opts,
            cancellationToken);

        var functionCalls = responseMessage.Contents.OfType<FunctionCallContent>().ToList();
        var text = response.Text ?? "";

        var toolCallOutcome = await this.HandleToolCallsIfAnyAsync(
            state, systemContext, setup, functionCalls, text, seenAssistantTurns, pullRequestId, cancellationToken);

        if (toolCallOutcome == ToolCallOutcome.RepeatedTurn)
        {
            return TurnOutcome.RepeatedTurn;
        }

        if (toolCallOutcome == ToolCallOutcome.ToolCallsHandled)
        {
            return TurnOutcome.Continue;
        }

        // No tool calls on this turn: capture the text so the forced-final path sees the
        // latest non-empty assistant text instead of always running an extra round-trip.
        if (!string.IsNullOrWhiteSpace(text))
        {
            state.LastTextResponse = text;
        }

        if (TryParseAgenticResponse(text, out var dto) && dto?.ConfidenceEvaluations is not null)
        {
            var scores = dto.ConfidenceEvaluations
                .Where(e => e.Concern is not null)
                .Select(e => new ConfidenceScore(e.Concern!, e.Confidence))
                .ToList()
                .AsReadOnly();

            state.RecordConfidenceSnapshot(scores);
            LogConfidenceSnapshot(logger, state.Iteration, scores.Count);

            var allMeetThreshold = scores.Count > 0 && scores.All(s => s.Score >= opts.ConfidenceThreshold);
            // investigation_complete: false means the AI explicitly signals it needs more tool calls;
            // honour that regardless of confidence scores. Only LoopComplete is an unconditional escape hatch.
            var investigationIncomplete = dto.InvestigationComplete == false;
            if (dto.LoopComplete || (allMeetThreshold && !investigationIncomplete))
            {
                LogLoopComplete(logger, state.Iteration, allMeetThreshold, dto.LoopComplete);
                return TurnOutcome.TerminateLoop;
            }
        }
        else
        {
            // Pure review JSON without confidence_evaluations. Treated as final.
            return TurnOutcome.TerminateLoop;
        }

        return TurnOutcome.Continue;
    }

    private async Task RecordTurnProtocolEventsAsync(
        ReviewSystemContext systemContext,
        ReviewLoopState state,
        ChatMessage responseMessage,
        AiTokenUsage usage,
        long? inputTokens,
        long? outputTokens,
        long? cachedInputTokens,
        string? inputSample,
        string? systemPrompt,
        IList<ChatMessage> messagesToSend,
        AiReviewOptions opts,
        CancellationToken cancellationToken)
    {
        if (!systemContext.ActiveProtocolId.HasValue || systemContext.ProtocolRecorder is null)
        {
            return;
        }

        // Structured, write-time-bounded assistant-turn record: verbatim text, optional bounded
        // reasoning, and each tool call as {name, arguments}. Function-call-only turns still record
        // their calls (rather than collapsing to a bare name list) and carry no text.
        var outputSample = AssistantTurnOutputRecord.Build(
            responseMessage,
            systemContext.CapturesReasoning(opts),
            opts.MaxReasoningSummaryChars);
        await systemContext.ProtocolRecorder.RecordAiCallAsync(
            systemContext.ActiveProtocolId.Value,
            state.Iteration,
            inputTokens,
            outputTokens,
            inputSample,
            systemPrompt,
            outputSample,
            cancellationToken,
            cachedInputTokens: cachedInputTokens,
            cacheWriteTokens: usage.IsEstimated ? null : usage.CacheWriteTokens,
            reasoningTokens: usage.IsEstimated ? null : usage.ReasoningTokens,
            cacheStatus: ResolveCacheStatus(systemContext, cachedInputTokens, messagesToSend),
            cacheMissCategory: ResolveCacheMissCategory(systemContext, cachedInputTokens, messagesToSend),
            prefixEligibility: ResolvePrefixEligibility(systemContext, messagesToSend));
        await RecordSessionBindingEventIfNeededAsync(systemContext, state, cancellationToken);
        await RecordSessionTurnEventAsync(systemContext, state, inputSample, outputSample, cancellationToken);
    }

    private async Task<ToolCallOutcome> HandleToolCallsIfAnyAsync(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        TransportSetup setup,
        IReadOnlyList<FunctionCallContent> functionCalls,
        string text,
        HashSet<string> seenAssistantTurns,
        int pullRequestId,
        CancellationToken cancellationToken)
    {
        if (functionCalls.Count == 0)
        {
            return ToolCallOutcome.NoToolCalls;
        }

        // Repeated-turn fingerprint check runs BEFORE the tool-invocation loop so a duplicate
        // assistant turn short-circuits without re-invoking the tools (matches the pre-refactor
        // ordering, and prevents the tool from being called twice in a row on a stuck turn).
        var turnFingerprint = BuildAssistantTurnFingerprint(text, functionCalls);
        if (turnFingerprint is not null && !seenAssistantTurns.Add(turnFingerprint))
        {
            LogRepeatedAssistantTurn(logger, pullRequestId, state.Iteration);
            return ToolCallOutcome.RepeatedTurn;
        }

        LogToolCallsReceived(logger, functionCalls.Count, state.Iteration);

        var toolResultContents = new List<AIContent>();
        foreach (var call in functionCalls)
        {
            var invocation = await this.InvokeToolAsync(call, setup.RawTools, cancellationToken);
            var boundedResultText = invocation.BoundedResultJson;
            toolResultContents.Add(new FunctionResultContent(call.CallId, boundedResultText));
            state.RecordToolCall(
                call.Name ?? "",
                invocation.ArgumentsJson,
                boundedResultText,
                invocation.StartedAt,
                invocation.CompletedAt,
                invocation.DurationMs,
                invocation.WaitDurationMs,
                invocation.ActiveDurationMs,
                invocation.TimingAvailability,
                invocation.ToolOutcome,
                invocation.PhaseTimings);

            await this.RecordToolCallProtocolEventAsync(systemContext, call, invocation, state, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            state.LastTextResponse = text;
        }

        state.Messages.Add(new ChatMessage(ChatRole.Tool, toolResultContents));
        state.CompactReplayHistory();
        systemContext.ReviewSession = state.Session;
        return ToolCallOutcome.ToolCallsHandled;
    }

    private async Task RecordToolCallProtocolEventAsync(
        ReviewSystemContext systemContext,
        FunctionCallContent call,
        ToolInvocationTelemetry invocation,
        ReviewLoopState state,
        CancellationToken cancellationToken)
    {
        if (!systemContext.ActiveProtocolId.HasValue || systemContext.ProtocolRecorder is null)
        {
            return;
        }

        await systemContext.ProtocolRecorder.RecordToolCallAsync(
            systemContext.ActiveProtocolId.Value,
            call.Name ?? "",
            invocation.ArgumentsJson,
            invocation.BoundedResultJson,
            state.Iteration,
            cancellationToken,
            invocation.StartedAt,
            invocation.CompletedAt,
            invocation.DurationMs,
            invocation.WaitDurationMs,
            invocation.ActiveDurationMs,
            invocation.TimingAvailability,
            invocation.ToolOutcome,
            invocation.PhaseTimings,
            invocation.WasBounded ? "Bounded" : null,
            invocation.WasBounded ? invocation.OriginalPayloadTokens : null,
            invocation.WasBounded ? invocation.BoundedPayloadTokens : null,
            invocation.WasBounded ? true : null);
    }

    private async Task<string> RunForcedFinalTurnAsync(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        TransportSetup setup,
        IChatClient effectiveClient,
        Func<IEnumerable<ChatMessage>, ChatOptions, Task<ChatResponse>> getResponse,
        int pullRequestId,
        AiReviewOptions opts,
        CancellationToken cancellationToken)
    {
        // If the loop exited without ever capturing a text response (e.g., iteration limit hit
        // while the AI was still making tool calls), do one final forced call that forbids tool calls so
        // the AI can emit its best-effort review from the context gathered so far.
        LogForcingFinalReview(logger, pullRequestId, state.Iteration);
        PrepareForForcedFinalTurn(state);
        systemContext.ReviewSession = state.Session;
        state.Messages.Add(
            new ChatMessage(
                ChatRole.User,
                "Iteration limit reached. Provide your final review now. " +
                "CRITICAL: Your entire response must be a single raw JSON object with keys: " +
                "summary, comments, confidence_evaluations, loop_complete (set to true), investigation_complete (set to true). " +
                "Do NOT use markdown code fences. Do NOT add any text outside the JSON. " +
                "The response must start with '{' and end with '}'."));
        var finalOptions = CreateTextAnswerOptions(setup.ChatOptions, setup.EffectiveModelId, systemContext.Temperature)
            .ApplyReasoning(
                systemContext.CapturesReasoning(opts),
                systemContext.ActiveReasoningLevel,
                systemContext.RuntimeCapabilities.ReasoningLevels,
                systemContext.RuntimeCapabilities.PrefersResponsesApi);
        ChatResponse finalResponse;
        try
        {
            finalResponse = await getResponse(
                BuildMessagesForForcedFinalTurn(state),
                finalOptions);
        }
        catch (Exception ex) when (this.TryDowngradeProviderManagedSession(state, systemContext, ex))
        {
            systemContext.ReviewSession = state.Session;
            finalResponse = await getResponse(
                BuildMessagesForForcedFinalTurn(state),
                finalOptions);
        }

        var finalCachedInputTokens = finalResponse.Usage?.CachedInputTokenCount;
        var finalUsage = AiTokenUsageExtractor.FromResponse(finalResponse);
        state.AccumulateTokens(finalUsage);
        state.UpdateContinuationHandle(CreateContinuationHandle(finalResponse, state), finalResponse.ContinuationToken);
        var lastTextResponse = finalResponse.Text ?? "";

        if (systemContext.ActiveProtocolId.HasValue && systemContext.ProtocolRecorder is not null)
        {
            await systemContext.ProtocolRecorder.RecordAiCallAsync(
                systemContext.ActiveProtocolId.Value,
                state.Iteration,
                finalResponse.Usage?.InputTokenCount,
                finalResponse.Usage?.OutputTokenCount,
                GetInputSample(BuildMessagesForForcedFinalTurn(state)),
                GetSystemPrompt(BuildMessagesForForcedFinalTurn(state)),
                lastTextResponse,
                cancellationToken,
                "ai_call_forced_final",
                cachedInputTokens: finalCachedInputTokens,
                cacheWriteTokens: finalUsage.IsEstimated ? null : finalUsage.CacheWriteTokens,
                reasoningTokens: finalUsage.IsEstimated ? null : finalUsage.ReasoningTokens,
                cacheStatus: ResolveCacheStatus(systemContext, finalCachedInputTokens, BuildMessagesForForcedFinalTurn(state)),
                cacheMissCategory: ResolveCacheMissCategory(systemContext, finalCachedInputTokens, BuildMessagesForForcedFinalTurn(state)),
                prefixEligibility: ResolvePrefixEligibility(systemContext, BuildMessagesForForcedFinalTurn(state)),
                finalizationAttemptKind: "ForcedFinal",
                finalizationReason: "iteration_limit_reached",
                finalizationOutcome: string.IsNullOrWhiteSpace(lastTextResponse) ? "StillInvalid" : "ProducedFinalText");
        }

        if (string.IsNullOrWhiteSpace(lastTextResponse))
        {
            throw new InvalidOperationException(
                $"AI returned an empty response for the forced final review of PR {pullRequestId}. " +
                "Review job cannot be completed.");
        }

        return lastTextResponse;
    }

    private enum TurnOutcome
    {
        Continue,
        TerminateLoop,
        RepeatedTurn,
    }

    private enum ToolCallOutcome
    {
        NoToolCalls,
        ToolCallsHandled,
        RepeatedTurn,
    }

    private sealed record TransportSetup(
        IReadOnlyList<AIFunction> RawTools,
        IReadOnlyList<AITool> TransportTools,
        ChatOptions ChatOptions,
        string EffectiveModelId,
        IManagedReviewSessionTransport? ManagedSessionTransport,
        ReviewResult? SkippedReview);

    private async Task<string> RepairFinalResponseIfNeededAsync(
        IChatClient effectiveClient,
        IManagedReviewSessionTransport? managedSessionTransport,
        ReviewLoopState state,
        ChatOptions chatOptions,
        string effectiveModelId,
        ReviewSystemContext systemContext,
        int pullRequestId,
        string lastTextResponse,
        CancellationToken cancellationToken)
    {
        if (!NeedsFinalResponseRepair(lastTextResponse))
        {
            return lastTextResponse;
        }

        LogForcingSchemaCorrection(logger, pullRequestId, state.Iteration);
        state.Messages.Add(new ChatMessage(ChatRole.Assistant, lastTextResponse));
        state.Messages.Add(
            new ChatMessage(
                ChatRole.User,
                "Your previous response was invalid for the required final review output. You MUST reformat it now. " +
                "Output a single raw JSON object with EXACTLY these keys: " +
                "\"summary\" (plain string), " +
                "\"comments\" (array — move ALL review findings here as {\"file_path\": \"...\", \"line_number\": <int|null — the \"N | \" annotation shown on the cited line>, \"severity\": " +
                CommentSeverityVocabulary + ", \"message\": \"...\"}), " +
                "\"confidence_evaluations\" (array), " +
                "\"investigation_complete\": true, " +
                "\"loop_complete\": true. " +
                "The response must start with '{' and end with '}'. No markdown fences. No other keys."));

        var correctionOptions = CreateTextAnswerOptions(chatOptions, effectiveModelId, systemContext.Temperature)
            .ApplyReasoning(
                systemContext.CapturesReasoning(options.Value),
                systemContext.ActiveReasoningLevel,
                systemContext.RuntimeCapabilities.ReasoningLevels,
                systemContext.RuntimeCapabilities.PrefersResponsesApi);

        // Apply the same context-window budget to the schema-repair call, which sends the accumulated transcript
        // directly rather than through the loop's choke point.
        var repairMessages = await this.ApplyPerTurnContextBudgetAsync(
            state.Messages,
            systemContext,
            state.TokenizerName,
            state.InputBudgetTokens,
            state.Iteration,
            cancellationToken);

        ChatResponse correctionResponse;
        try
        {
            correctionResponse = ShouldUseAgentFrameworkManagedSession(state, systemContext, managedSessionTransport)
                ? await managedSessionTransport!.GetResponseAsync(repairMessages, correctionOptions, cancellationToken)
                : await effectiveClient.GetResponseAsync(repairMessages, correctionOptions, cancellationToken);
        }
        catch (Exception ex) when (this.TryDowngradeProviderManagedSession(state, systemContext, ex))
        {
            systemContext.ReviewSession = state.Session;
            correctionResponse = await effectiveClient.GetResponseAsync(repairMessages, correctionOptions, cancellationToken);
        }

        var correctionCachedInputTokens = correctionResponse.Usage?.CachedInputTokenCount;
        var correctionUsage = AiTokenUsageExtractor.FromResponse(correctionResponse);
        state.AccumulateTokens(correctionUsage);

        var corrected = correctionResponse.Text ?? string.Empty;
        if (systemContext.ActiveProtocolId.HasValue && systemContext.ProtocolRecorder is not null)
        {
            await systemContext.ProtocolRecorder.RecordAiCallAsync(
                systemContext.ActiveProtocolId.Value,
                state.Iteration,
                correctionResponse.Usage?.InputTokenCount,
                correctionResponse.Usage?.OutputTokenCount,
                GetInputSample(state.Messages),
                GetSystemPrompt(state.Messages),
                corrected,
                cancellationToken,
                "ai_call_schema_repair",
                cachedInputTokens: correctionCachedInputTokens,
                cacheWriteTokens: correctionUsage.IsEstimated ? null : correctionUsage.CacheWriteTokens,
                reasoningTokens: correctionUsage.IsEstimated ? null : correctionUsage.ReasoningTokens,
                cacheStatus: ResolveCacheStatus(systemContext, correctionCachedInputTokens, state.Messages),
                cacheMissCategory: ResolveCacheMissCategory(systemContext, correctionCachedInputTokens, state.Messages),
                prefixEligibility: ResolvePrefixEligibility(systemContext, state.Messages),
                finalizationAttemptKind: "SchemaRepair",
                finalizationReason: "malformed_or_incomplete_final_response",
                finalizationOutcome: string.IsNullOrWhiteSpace(corrected) ? "StillInvalid" : "ProducedValidCandidate");
        }

        return string.IsNullOrWhiteSpace(corrected)
            ? lastTextResponse
            : corrected;
    }

    private static AgentReviewSessionMode ResolveInitialSessionMode(ReviewSystemContext systemContext)
    {
        if (systemContext.ReviewGroupLabel is not null)
        {
            // Local replay can measure the whole transcript against the client's group input limit on each turn.
            return AgentReviewSessionMode.LocalManagedSession;
        }

        if (systemContext.PerFileHint is null)
        {
            return AgentReviewSessionMode.StatelessReplay;
        }

        return systemContext.RuntimeCapabilities.SupportsManagedRemoteConversation
            ? AgentReviewSessionMode.ProviderManagedSession
            : AgentReviewSessionMode.LocalManagedSession;
    }

    internal static int ResolveMaxOutputTokens(AiReviewOptions opts, FileComplexityTier? tier)
    {
        return tier switch
        {
            FileComplexityTier.Low => opts.MaxOutputTokensLow,
            FileComplexityTier.Medium => opts.MaxOutputTokensMedium,
            _ => opts.MaxOutputTokensHigh,
        };
    }

    private static CacheCallStatus ResolveCacheStatus(
        ReviewSystemContext systemContext,
        long? cachedInputTokens,
        IList<ChatMessage> messages)
    {
        var eligibility = ResolvePrefixEligibility(systemContext, messages);
        if (eligibility is PrefixEligibilityStatus.NotApplicable)
        {
            return CacheCallStatus.NotApplicable;
        }

        if (!systemContext.RuntimeCapabilities.SupportsPromptCaching)
        {
            return CacheCallStatus.Unsupported;
        }

        if (eligibility is not PrefixEligibilityStatus.Eligible)
        {
            return CacheCallStatus.Ineligible;
        }

        if (!cachedInputTokens.HasValue)
        {
            return CacheCallStatus.Unobservable;
        }

        return cachedInputTokens.Value > 0
            ? CacheCallStatus.Hit
            : CacheCallStatus.Miss;
    }

    private static string? ResolveCacheMissCategory(
        ReviewSystemContext systemContext,
        long? cachedInputTokens,
        IList<ChatMessage> messages)
    {
        var status = ResolveCacheStatus(systemContext, cachedInputTokens, messages);
        return status switch
        {
            CacheCallStatus.Unsupported => "provider_unsupported",
            CacheCallStatus.Unobservable => "provider_detail_unavailable",
            CacheCallStatus.Ineligible => "prefix_changed",
            CacheCallStatus.Miss => "provider_cache_expired",
            CacheCallStatus.RoutingOverflow => "provider_routing_overflow",
            _ => null,
        };
    }

    private static PrefixEligibilityStatus ResolvePrefixEligibility(ReviewSystemContext systemContext, IList<ChatMessage> messages)
    {
        if ((systemContext.PerFileHint is null && systemContext.ReviewGroupLabel is null) || messages.Count == 0)
        {
            return PrefixEligibilityStatus.NotApplicable;
        }

        var systemPrefix = GetSystemPrompt(messages);
        if (string.IsNullOrWhiteSpace(systemPrefix))
        {
            return PrefixEligibilityStatus.NotApplicable;
        }

        return EstimateTokenCount(systemPrefix) >= 1024
            ? PrefixEligibilityStatus.Eligible
            : PrefixEligibilityStatus.IneligibleTooShort;
    }

    private static string BoundToolResult(string resultText, int maxCharacters)
    {
        if (resultText.Length <= maxCharacters)
        {
            return resultText;
        }

        // Slice on the raw text length. Never end the slice on a lone high surrogate, because that would
        // corrupt the boundary character. (Because raw string results are unwrapped by
        // SerializeToolResult before bounding, the slice can no longer split a JSON escape sequence.)
        var cut = maxCharacters;
        if (cut > 0 && char.IsHighSurrogate(resultText[cut - 1]))
        {
            cut--;
        }

        var omitted = resultText.Length - cut;
        return resultText[..cut] +
               $"\n\n[Tool evidence bounded: omitted {omitted} characters from replay. Re-run the tool with a narrower range if exact context is needed.]";
    }

    /// <summary>
    ///     Bounds a per-turn input/output excerpt stored on the session-turn diagnostics event. The full
    ///     transcript already lives on the paired AI-call event, so only a short excerpt is retained here to
    ///     avoid duplicating the whole turn payload inside a JSON body that read-time truncation leaves intact.
    /// </summary>
    private static string? BoundSessionTurnSample(string? text)
    {
        const int maxCharacters = 512;
        if (string.IsNullOrEmpty(text) || text.Length <= maxCharacters)
        {
            return text;
        }

        var cut = maxCharacters;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        var omitted = text.Length - cut;
        return text[..cut] + $"… [{omitted} chars omitted; full text on the paired AI-call event]";
    }

    /// <summary>
    ///     Serialises a tool result for replay to the model. Tool functions surface their result as a
    ///     <see cref="JsonElement" /> (or, for some paths, a plain <see cref="string" />). When the result is a
    ///     string scalar (for example file contents from <c>get_file_content</c>), re-serialising it double-encodes the
    ///     payload: newlines, tabs and especially <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c> expand into escape
    ///     sequences (<c>&lt;</c> becomes six characters) that inflate the tokens sent to the model on every
    ///     replay. Unwrap the string scalar and pass the raw text through instead; Microsoft.Extensions.AI
    ///     forwards a string <see cref="FunctionResultContent.Result" /> verbatim. Non-string results keep their
    ///     structured JSON form.
    /// </summary>
    private static string SerializeToolResult(object? result)
    {
        return result switch
        {
            string raw => raw,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
            _ => JsonSerializer.Serialize(result, JsonOptions),
        };
    }

    private static int EstimateTokenCount(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        return Math.Max(1, text.Length / 4);
    }

    /// <summary>
    ///     Trims accumulated tool-result history in the outgoing message list to fit the input budget, and
    ///     records a protocol event and log marker when trimming occurs. The trimmed list is then run through
    ///     <see cref="RemoveUnansweredToolCalls" /> so a full-transcript replay never carries an orphaned tool
    ///     call. Returns the message list to send.
    /// </summary>
    private async Task<IReadOnlyList<ChatMessage>> ApplyPerTurnContextBudgetAsync(
        IReadOnlyList<ChatMessage> messages,
        ReviewSystemContext systemContext,
        string? tokenizerName,
        int inputBudget,
        int iteration,
        CancellationToken ct)
    {
        var trim = ReviewContextBudget.TrimToolHistoryToBudget(
            messages, tokenizerName, inputBudget, includeToolArguments: systemContext.ReviewGroupLabel is not null);
        var fileLabel = systemContext.ReviewGroupLabel ?? systemContext.PerFileHint?.FilePath ?? "whole-pr";
        if (trim.Trimmed)
        {
            LogContextBudgetTrimmed(logger, fileLabel, iteration, trim.EstimatedTokensBefore, trim.EstimatedTokensAfter);
            await this.RecordContextBudgetEventAsync(
                systemContext,
                ReviewProtocolEventNames.ContextBudgetTrimmed,
                JsonSerializer.Serialize(
                    new
                    {
                        filePath = fileLabel,
                        iteration,
                        inputBudget,
                        estimatedTokensBefore = trim.EstimatedTokensBefore,
                        estimatedTokensAfter = trim.EstimatedTokensAfter,
                        compactedToolMessages = trim.CompactedMessageCount,
                    },
                    JsonOptions),
                ct);
        }

        var outgoing = RemoveUnansweredToolCalls(trim.Messages);
        if (systemContext.ReviewGroupLabel is not null)
        {
            var maxContextTokens = ReviewContextBudget.ResolveMaxContextTokens(systemContext.MaxContextTokens);
            var remaining = ReviewGroupPrompt.Classify(outgoing, systemContext, inputBudget, maxContextTokens);
            var skipped = await this.HandlePreflightSkipAsync(remaining, systemContext, fileLabel, inputBudget, ct);
            if (skipped is not null)
            {
                throw new ReviewGroupContextBudgetExceededException(skipped.Summary);
            }
        }

        return outgoing;
    }

    private sealed class ReviewGroupContextBudgetExceededException(string message) : Exception(message);

    /// <summary>
    ///     Removes assistant tool calls that are not answered by a tool result in the immediately following
    ///     message, returning a sanitized copy of the outgoing list (the input, and thus
    ///     <see cref="ReviewLoopState.Messages" />, is never mutated). Strict providers, such as Anthropic
    ///     reached through the LiteLLM Responses to Anthropic translation, reject a full-transcript replay that contains a
    ///     <c>tool_use</c> block whose <c>tool_result</c> does not follow it. The review loop can produce exactly
    ///     that: when it breaks on a repeated assistant turn (see the turn-fingerprint guard) the unserviced tool
    ///     call is already in the transcript, and the schema-repair step then appends further messages behind it,
    ///     leaving the call orphaned mid-transcript.
    ///     <para>
    ///     Only unanswered tool <em>calls</em> are dropped, never tool <em>results</em>. This is what makes the
    ///     pass safe across session modes: a provider-managed continuation submits a lone tool result whose call
    ///     is retained server-side, so results must survive, and because such a delta carries no assistant tool
    ///     call, this pass is a no-op there. It only ever changes full-replay payloads, where the pairing
    ///     invariant must hold locally. When a call is removed, any accompanying assistant text is kept; an
    ///     assistant message left with no content is dropped entirely.
    ///     </para>
    /// </summary>
    private static IReadOnlyList<ChatMessage> RemoveUnansweredToolCalls(IReadOnlyList<ChatMessage> messages)
    {
        static HashSet<string> ResultCallIdsAfter(IReadOnlyList<ChatMessage> list, int index) =>
            index + 1 < list.Count
                ? list[index + 1].Contents.OfType<FunctionResultContent>()
                    .Select(result => result.CallId)
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

        static bool HasUnansweredCall(IReadOnlyList<ChatMessage> list, int index)
        {
            var answered = ResultCallIdsAfter(list, index);
            return list[index].Contents.OfType<FunctionCallContent>()
                .Any(call => !answered.Contains(call.CallId));
        }

        var hasOrphan = false;
        for (var i = 0; i < messages.Count; i++)
        {
            if (HasUnansweredCall(messages, i))
            {
                hasOrphan = true;
                break;
            }
        }

        if (!hasOrphan)
        {
            return messages;
        }

        var sanitized = new List<ChatMessage>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (!HasUnansweredCall(messages, i))
            {
                sanitized.Add(message);
                continue;
            }

            var answered = ResultCallIdsAfter(messages, i);
            var keptContents = message.Contents
                .Where(content => content is not FunctionCallContent call || answered.Contains(call.CallId))
                .ToList();

            if (keptContents.Count > 0)
            {
                sanitized.Add(new ChatMessage(message.Role, keptContents));
            }
        }

        return sanitized;
    }

    /// <summary>
    ///     Degrades the assembled per-file payload to diff-only. Preferentially drops just the prefetched
    ///     file-content windows and rebuilds the per-file context message so the persona, per-file framing, and
    ///     output-schema reminder survive (keeping two system messages so continuation turns still carry system
    ///     guidance). Falls back to dropping the whole per-file context message when the lean payload still would
    ///     not fit, or when there is no per-file context to slim (whole-PR path).
    /// </summary>
    private static void DegradeToDiffOnly(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        string? tokenizerName,
        int inputBudget)
    {
        if (systemContext.PerFileHint is { } hint && hint.PrefetchedContextEvidence.Count > 0)
        {
            var secondSystemIndex = -1;
            var systemSeen = 0;
            for (var i = 0; i < state.Messages.Count; i++)
            {
                if (state.Messages[i].Role == ChatRole.System && ++systemSeen == 2)
                {
                    secondSystemIndex = i;
                    break;
                }
            }

            if (secondSystemIndex >= 0)
            {
                systemContext.PerFileHint = hint with { PrefetchedContextEvidence = [] };
                var leanContext = ReviewPrompts.BuildPerFileContextPrompt(systemContext, hint.FilePath, hint.FileIndex, hint.TotalFiles);
                var candidate = state.Messages.ToList();
                candidate[secondSystemIndex] = new ChatMessage(ChatRole.System, leanContext);

                if (ReviewContextBudget.EstimateMessagesTokens(tokenizerName, candidate) <= inputBudget)
                {
                    state.Messages[secondSystemIndex] = candidate[secondSystemIndex];
                    state.SetPersistentMessages(ToDurableBaseline(state.Messages));
                    return;
                }
            }
        }

        // No per-file context message to slim, or the lean payload still exceeds the budget: keep only the
        // first system message and the diff so the initial send is guaranteed to fit.
        var diffOnly = ReviewContextBudget.ToDiffOnly(state.Messages);
        state.Messages.Clear();
        state.Messages.AddRange(diffOnly);
        state.SetPersistentMessages(ToDurableBaseline(diffOnly));
    }

    /// <summary>
    ///     Selects the messages that form the durable replay baseline: the system prefix plus the user message
    ///     carrying the diff. Anything the loop produces later (assistant turns and tool results) is transient and
    ///     must stay out of the baseline, since compaction replaces it with the working-memory summary.
    /// </summary>
    private static IEnumerable<ChatMessage> ToDurableBaseline(IEnumerable<ChatMessage> messages)
    {
        return messages.Where(message => message.Role == ChatRole.System || message.Role == ChatRole.User);
    }

    private async Task RecordContextBudgetEventAsync(
        ReviewSystemContext systemContext,
        string eventName,
        string details,
        CancellationToken ct)
    {
        if (systemContext.ActiveProtocolId is not { } protocolId || systemContext.ProtocolRecorder is null)
        {
            return;
        }

        await systemContext.ProtocolRecorder.RecordReviewStrategyEventAsync(protocolId, eventName, details, output: null, error: null, ct);
    }

    private static string BuildContextBudgetDetails(string fileLabel, ContextBudgetPreflight preflight)
    {
        return JsonSerializer.Serialize(
            new
            {
                filePath = fileLabel,
                classification = preflight.Classification.ToString(),
                maxContextTokens = preflight.MaxContextTokens,
                inputBudget = preflight.InputBudgetTokens,
                estimatedInputTokens = preflight.EstimatedInputTokens,
            },
            JsonOptions);
    }

    private static bool ShouldUseAgentFrameworkManagedSession(ReviewSystemContext systemContext)
    {
        return systemContext.ReviewGroupLabel is null &&
               systemContext.PerFileHint is not null &&
               systemContext.RuntimeCapabilities.SupportsManagedRemoteConversation;
    }

    private static bool ShouldUseAgentFrameworkManagedSession(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        IManagedReviewSessionTransport? managedSessionTransport)
    {
        return managedSessionTransport is not null &&
               state.Session.Mode == AgentReviewSessionMode.ProviderManagedSession &&
               ShouldUseAgentFrameworkManagedSession(systemContext);
    }

    private static void ApplySessionModeToOptions(ChatOptions chatOptions, ReviewLoopState state)
    {
        chatOptions.ConversationId = null;
        chatOptions.ContinuationToken = null;

        if (state.Session.Mode != AgentReviewSessionMode.ProviderManagedSession)
        {
            return;
        }

        var handle = state.Session.ContinuationHandle;
        if (state.Iteration == 1 && !string.IsNullOrWhiteSpace(handle?.ProviderSessionId))
        {
            chatOptions.ConversationId = handle.ProviderSessionId;
        }

        if (state.ProviderContinuationToken is not null)
        {
            chatOptions.ContinuationToken = state.ProviderContinuationToken;
        }
    }

    private static IList<ChatMessage> BuildMessagesForCurrentTurn(ReviewLoopState state)
    {
        return state.Session.Mode switch
        {
            AgentReviewSessionMode.ProviderManagedSession => BuildProviderManagedMessages(state),
            AgentReviewSessionMode.LocalManagedSession => BuildLocalManagedMessages(state),
            _ => BuildStatelessReplayMessages(state),
        };
    }

    private static IList<ChatMessage> BuildProviderManagedMessages(ReviewLoopState state)
    {
        if (state.Iteration == 1 || state.Session.ContinuationHandle is null)
        {
            return BuildStatelessReplayMessages(state);
        }

        return GetProviderContinuationMessages(state);
    }

    private static IList<ChatMessage> BuildLocalManagedMessages(ReviewLoopState state)
    {
        if (state.Iteration == 1)
        {
            return BuildStatelessReplayMessages(state);
        }

        // Keep the durable system prefix (global persona + per-file context) stable and first on every turn
        // so the whole prefix stays eligible for the provider's automatic prefix caching.
        var messages = state.PersistentMessages.ToList();

        var retainedEvidence = state.RetainToolEvidence ? state.BuildRetainedEvidenceMessage() : null;
        if (retainedEvidence is not null)
        {
            messages.Add(retainedEvidence);
        }
        else if (!string.IsNullOrWhiteSpace(state.CompactedPayloadSummary))
        {
            messages.Add(
                new ChatMessage(
                    ChatRole.System,
                    $"Working memory summary for prior bulky context: {state.CompactedPayloadSummary}"));
        }

        messages.AddRange(GetContinuationMessages(state));

        return messages;
    }

    private static IList<ChatMessage> BuildStatelessReplayMessages(ReviewLoopState state)
    {
        // Retained tool evidence is injected immediately after the durable system/user prefix so the prefix
        // stays byte-stable (and cacheable) while previously fetched content remains available without a re-fetch.
        var retainedEvidence = state.RetainToolEvidence ? state.BuildRetainedEvidenceMessage() : null;
        if (retainedEvidence is null)
        {
            return state.Messages;
        }

        var insertAt = Math.Min(state.PersistentMessages.Count, state.Messages.Count);
        var withEvidence = new List<ChatMessage>(state.Messages.Count + 1);
        withEvidence.AddRange(state.Messages.Take(insertAt));
        withEvidence.Add(retainedEvidence);
        withEvidence.AddRange(state.Messages.Skip(insertAt));
        return withEvidence;
    }

    /// <summary>
    ///     Builds the options of a turn that has to answer in text after the loop called tools: the forced final turn and
    ///     the schema repair. The turn keeps the tool definitions of the loop and forbids tool calls. Anthropic refuses a
    ///     transcript that contains tool calls but no tool definitions, and models that bind a thinking block to the request
    ///     it was created in refuse a replayed block once the tool list differs.
    /// </summary>
    private static ChatOptions CreateTextAnswerOptions(ChatOptions loopOptions, string? modelId, float? temperature)
    {
        var hasTools = loopOptions.Tools is { Count: > 0 };
        return new ChatOptions
        {
            MaxOutputTokens = loopOptions.MaxOutputTokens,
            ModelId = modelId,
            Temperature = temperature,
            Tools = hasTools ? [.. loopOptions.Tools!] : null,
            ToolMode = hasTools ? ChatToolMode.None : null,
        };
    }

    private static IList<ChatMessage> BuildMessagesForForcedFinalTurn(ReviewLoopState state)
    {
        return state.Session.Mode == AgentReviewSessionMode.ProviderManagedSession && state.Messages.Count > 0
            ? [state.Messages[^1]]
            : state.Messages;
    }

    private static void PrepareForForcedFinalTurn(ReviewLoopState state)
    {
        if (!HasDanglingFunctionCall(state.Messages))
        {
            return;
        }

        state.Messages.RemoveAt(state.Messages.Count - 1);
        if (state.Session.Mode == AgentReviewSessionMode.ProviderManagedSession)
        {
            state.RecordFallback(
                AgentReviewSessionMode.LocalManagedSession,
                "provider_session_forced_final_after_unhandled_tool_call",
                "dropped unresolved provider tool call before forced final response");
        }
    }

    private static IList<ChatMessage> GetContinuationMessages(ReviewLoopState state)
    {
        if (state.Messages.Count == 0)
        {
            return [];
        }

        var transientStartIndex = Math.Min(state.PersistentMessages.Count, state.Messages.Count);
        var transientMessages = state.Messages.Skip(transientStartIndex).ToList();
        if (transientMessages.Count > 0)
        {
            return transientMessages;
        }

        return [state.Messages[^1]];
    }

    private static IList<ChatMessage> GetProviderContinuationMessages(ReviewLoopState state)
    {
        if (state.Messages.Count == 0)
        {
            return [];
        }

        // Provider-managed sessions already retain earlier user/assistant turns server-side.
        // Follow-up requests should submit only the newly produced local continuation message,
        // typically the tool result that answers the provider's last function call.
        var latestMessage = state.Messages[^1];
        return latestMessage.Role == ChatRole.System
            ? []
            : [latestMessage];
    }

    private static bool HasDanglingFunctionCall(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return false;
        }

        var latestMessage = messages[^1];
        return latestMessage.Role == ChatRole.Assistant &&
               latestMessage.Contents.OfType<FunctionCallContent>().Any() &&
               !latestMessage.Contents.OfType<FunctionResultContent>().Any();
    }

    private static void AppendResponseToState(ReviewLoopState state, ChatResponse response)
    {
        if (state.Session.Mode == AgentReviewSessionMode.ProviderManagedSession &&
            state.Iteration > 1 &&
            state.Session.ContinuationHandle is not null)
        {
            state.Messages.Clear();
            state.Messages.AddRange(state.PersistentMessages);
        }

        state.Messages.AddRange(response.Messages);
    }

    private static SessionContinuationHandle? CreateContinuationHandle(ChatResponse response, ReviewLoopState state)
    {
        if (state.Session.Mode != AgentReviewSessionMode.ProviderManagedSession)
        {
            return null;
        }

        var previousHandle = state.Session.ContinuationHandle;
        var conversationId = response.ConversationId;
        var responseId = response.ResponseId;
        var providerSessionId = conversationId ?? previousHandle?.ProviderSessionId;
        var providerResponseId = responseId ?? previousHandle?.ProviderResponseId;

        if (string.IsNullOrWhiteSpace(providerSessionId) && string.IsNullOrWhiteSpace(providerResponseId))
        {
            return previousHandle;
        }

        return new SessionContinuationHandle(
            !string.IsNullOrWhiteSpace(providerSessionId)
                ? SessionContinuationHandleType.ProviderSession
                : SessionContinuationHandleType.ProviderResponseChain,
            providerSessionId ?? providerResponseId,
            providerSessionId,
            providerResponseId,
            DateTimeOffset.UtcNow);
    }

    private static async Task RecordSessionBindingEventIfNeededAsync(
        ReviewSystemContext systemContext,
        ReviewLoopState state,
        CancellationToken cancellationToken)
    {
        if (!systemContext.ActiveProtocolId.HasValue ||
            systemContext.ProtocolRecorder is null ||
            state.Session.Mode != AgentReviewSessionMode.ProviderManagedSession ||
            state.Iteration != 1 ||
            string.IsNullOrWhiteSpace(state.Session.RemoteConversationId))
        {
            return;
        }

        await systemContext.ProtocolRecorder.RecordReviewStrategyEventAsync(
            systemContext.ActiveProtocolId.Value,
            ReviewProtocolEventNames.ReviewAgentSessionBinding,
            JsonSerializer.Serialize(
                new
                {
                    sessionOwnerId = state.Session.LocalSessionId,
                    conversationOwnerId = state.Session.ConversationOwnerId,
                    bindingMethod = string.IsNullOrWhiteSpace(state.Session.ContinuationHandle?.ProviderSessionId)
                        ? "reused_remote_binding"
                        : "created_remote_thread",
                    bindingOutcome = "succeeded",
                    promptMode = state.Session.ActivePromptMode,
                    remoteConversationId = state.Session.RemoteConversationId,
                    sessionMode = state.Session.Mode,
                }),
            JsonSerializer.Serialize(
                new
                {
                    providerResponseId = state.Session.ContinuationHandle?.ProviderResponseId,
                }),
            null,
            cancellationToken);
    }

    private bool TryDowngradeProviderManagedSession(
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        Exception ex)
    {
        if (state.Session.Mode != AgentReviewSessionMode.ProviderManagedSession)
        {
            return false;
        }

        var managedTransportException = ex as ManagedReviewSessionTransportException;
        AppendRecoveredMessages(state, managedTransportException?.RecoveredMessages);

        var isContinuationFailure = managedTransportException?.ContinuationStarted == true ||
                                    state.Iteration > 1 ||
                                    state.Session.ContinuationHandle is not null;

        state.RecordFallback(
            AgentReviewSessionMode.LocalManagedSession,
            isContinuationFailure
                ? "provider_session_continue_failed"
                : "provider_session_create_failed",
            "preserved durable system prompts and latest turn transcript");
        state.SetPersistentMessages(state.PersistentMessages.Count > 0 ? state.PersistentMessages : state.Messages);
        systemContext.ReviewSession = state.Session;
        this.RecordSessionFallbackEventIfNeededAsync(systemContext, state, CancellationToken.None).GetAwaiter().GetResult();
        LogProviderManagedSessionDowngraded(logger, state.Iteration, ex.Message);
        return true;
    }

    private static void AppendRecoveredMessages(ReviewLoopState state, IReadOnlyList<ChatMessage>? recoveredMessages)
    {
        if (recoveredMessages is null || recoveredMessages.Count == 0)
        {
            return;
        }

        state.Messages.AddRange(recoveredMessages);
    }

    private static async Task RecordSessionTurnEventAsync(
        ReviewSystemContext systemContext,
        ReviewLoopState state,
        string? inputSample,
        string? outputSample,
        CancellationToken cancellationToken)
    {
        if (!systemContext.ActiveProtocolId.HasValue || systemContext.ProtocolRecorder is null)
        {
            return;
        }

        var latestTurn = state.TurnHistory.Count > 0 ? state.TurnHistory[^1] : null;

        // The full input/output transcript for this turn is already persisted in full on the paired
        // ai_call_iter_N event (InputTextSample / OutputSummary). Re-storing it here, inside a JSON
        // payload that the read-time truncation leaves whole, duplicates tens of kilobytes per
        // turn. This event is about session/continuation mechanics, so keep only a short bounded excerpt.
        await systemContext.ProtocolRecorder.RecordReviewStrategyEventAsync(
            systemContext.ActiveProtocolId.Value,
            ReviewProtocolEventNames.ReviewAgentSessionTurn,
            JsonSerializer.Serialize(
                new
                {
                    turnNumber = latestTurn?.TurnNumber ?? state.Iteration,
                    sessionMode = state.Session.Mode,
                    contextStrategy = latestTurn?.ContextStrategy,
                    promptMode = latestTurn?.PromptMode ?? state.Session.ActivePromptMode,
                    newInputSummary = BoundSessionTurnSample(latestTurn?.NewInputSummary ?? inputSample),
                    replayedPayloadSummary = latestTurn?.ReplayedPayloadSummary,
                    compactedPayloadSummary = latestTurn?.CompactedPayloadSummary,
                    usedRemoteConversation = latestTurn?.UsedRemoteConversation,
                    usedLocalReplay = latestTurn?.UsedLocalReplay,
                    remoteConversationId = latestTurn?.RemoteConversationId,
                    providerSessionId = latestTurn?.ProviderSessionId,
                    providerResponseId = latestTurn?.ProviderResponseId,
                }),
            JsonSerializer.Serialize(
                new
                {
                    outputSample = BoundSessionTurnSample(outputSample),
                    continuationHandle = latestTurn?.ContinuationHandle,
                }),
            null,
            cancellationToken);

        if (state.Session.Fallbacks.Count == 0)
        {
            return;
        }

        var fallback = state.Session.Fallbacks[^1];
        if (fallback.TurnNumber != state.Iteration)
        {
            return;
        }

        await systemContext.ProtocolRecorder.RecordReviewStrategyEventAsync(
            systemContext.ActiveProtocolId.Value,
            ReviewProtocolEventNames.ReviewAgentSessionFallback,
            JsonSerializer.Serialize(
                new
                {
                    fromMode = fallback.FromMode,
                    toMode = fallback.ToMode,
                    fallback.Reason,
                    fallback.TurnNumber,
                    fallback.PreservedState,
                }),
            null,
            null,
            cancellationToken);
    }

    private async Task RecordSessionFallbackEventIfNeededAsync(
        ReviewSystemContext systemContext,
        ReviewLoopState state,
        CancellationToken cancellationToken)
    {
        if (!systemContext.ActiveProtocolId.HasValue || systemContext.ProtocolRecorder is null || state.Session.Fallbacks.Count == 0)
        {
            return;
        }

        var fallback = state.Session.Fallbacks[^1];
        await systemContext.ProtocolRecorder.RecordReviewStrategyEventAsync(
            systemContext.ActiveProtocolId.Value,
            ReviewProtocolEventNames.ReviewAgentSessionFallback,
            JsonSerializer.Serialize(
                new
                {
                    fromMode = fallback.FromMode,
                    toMode = fallback.ToMode,
                    fallback.Reason,
                    fallback.TurnNumber,
                    fallback.PreservedState,
                }),
            null,
            null,
            cancellationToken);
    }

    internal static List<AIFunction> BuildTools(
        IReviewContextTools? reviewTools,
        bool enableStructuralReferenceTools,
        bool enableLinkedItemTools,
        Action<FileReadRecord> recordFileRead,
        CancellationToken cancellationToken)
    {
        if (reviewTools is null)
        {
            return [];
        }

        var supportsProCursorTools = reviewTools is not IProCursorAvailabilityAware { SupportsProCursorTools: false };

        var getChangedFiles = AIFunctionFactory.Create(
            () => reviewTools.GetChangedFilesAsync(cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = "get_changed_files",
                Description =
                    "Get the list of all files changed in this pull request, including their paths and change types.",
            });

        var getFileTree = AIFunctionFactory.Create(
            (string branch) => reviewTools.GetFileTreeAsync(branch, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = "get_file_tree",
                Description = "Get the full file tree of the repository at the specified branch.",
            });

        var getFileContent = AIFunctionFactory.Create(
            async (string path, string branch, int startLine, int endLine) =>
            {
                var content = await reviewTools.GetFileContentAsync(path, branch, startLine, endLine, cancellationToken);

                // Measure the read for grounding at the source, from the raw content, before it is annotated
                // for the model or bounded for replay. The reread gate then never has to reconstruct it.
                recordFileRead(ReviewReadGroundingEvaluator.CreateReadRecord(path, startLine, endLine, content));

                return AnnotateFileContentToolResult(content, startLine);
            },
            new AIFunctionFactoryOptions
            {
                Name = "get_file_content",
                Description =
                    "Get the content of a file at a specific line range (1-based, inclusive). Every returned line is prefixed \"N | \" where N is its line number in the file — use N directly as line_number, never count lines. Use this to read full file contents when you only have a partial diff. Always use the PR source branch (shown in the per-file header) — never main or master.",
            });

        var searchSourceChangedFiles = AIFunctionFactory.Create(
            (string searchTerm, string? fileMask) => reviewTools.SearchSourceChangedFilesAsync(searchTerm, fileMask, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = BoundedReviewContextTools.SearchSourceChangedFilesToolName,
                Description =
                    "Search only the PR changed files on the source branch using a regex searchTerm and an optional glob fileMask. Returns structured matches, limitations, and truncation metadata.",
            });

        var searchTargetRepo = AIFunctionFactory.Create(
            (string searchTerm, string? fileMask) => reviewTools.SearchTargetRepoAsync(searchTerm, fileMask, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = BoundedReviewContextTools.SearchTargetRepoToolName,
                Description =
                    "Search the PR target branch across the whole repository using a regex searchTerm and an optional glob fileMask. Use this when you need baseline behavior from the merge target.",
            });

        var searchTargetChangedFiles = AIFunctionFactory.Create(
            (string searchTerm, string? fileMask) => reviewTools.SearchTargetChangedFilesAsync(searchTerm, fileMask, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = BoundedReviewContextTools.SearchTargetChangedFilesToolName,
                Description =
                    "Search only the PR changed paths on the target branch using a regex searchTerm and an optional glob fileMask. Use this to compare changed files against their target-branch baseline.",
            });

        var searchCode = AIFunctionFactory.Create(
            (
                    string queryText,
                    string searchMode,
                    string branchSide,
                    string pathScope,
                    string? language,
                    string? fileGlob,
                    string? pathPrefix,
                    bool excludeGenerated,
                    bool excludeTests) =>
                reviewTools.SearchCodeAsync(
                    new CodeSearchRequest(
                        queryText,
                        searchMode,
                        branchSide,
                        pathScope,
                        new CodeSearchFilterSet(language, fileGlob, pathPrefix, excludeGenerated, excludeTests)),
                    cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = BoundedReviewContextTools.SearchCodeToolName,
                Description =
                    "Search code content with explicit branchSide (source|target), pathScope (repository|changed_files), searchMode (exact_identifier|exact_phrase|regex|related_symbol|related_config_key|related_route|related_dependency_registration|related_exception_or_log), and optional filters: language, fileGlob, pathPrefix, excludeGenerated, excludeTests. Returns ranked structured matches and limitations.",
            });

        var searchPaths = AIFunctionFactory.Create(
            (
                    string queryText,
                    string matchMode,
                    string branchSide,
                    string pathScope,
                    string? language,
                    string? fileGlob,
                    string? pathPrefix,
                    bool excludeGenerated,
                    bool excludeTests) =>
                reviewTools.SearchPathsAsync(
                    new PathSearchRequest(
                        queryText,
                        matchMode,
                        branchSide,
                        pathScope,
                        new CodeSearchFilterSet(language, fileGlob, pathPrefix, excludeGenerated, excludeTests)),
                    cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = BoundedReviewContextTools.SearchPathsToolName,
                Description =
                    "Search repository-relative paths without reading file content. Use matchMode contains, exact_name, or exact_path_prefix with branchSide, pathScope, and optional language/fileGlob/pathPrefix/excludeGenerated/excludeTests filters. Returns ranked paths and limitations.",
            });

        var getRepositoryOverview = AIFunctionFactory.Create(
            (string branchSide) => reviewTools.GetRepositoryOverviewAsync(branchSide, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = BoundedReviewContextTools.GetRepositoryOverviewToolName,
                Description =
                    "Get a concise structured repository overview for branch_side source or target, including projects, entry points, module boundaries, tests, config, persistence, registration, docs/specs, and limitations.",
            });

        var getFileNeighborhood = AIFunctionFactory.Create(
            (string filePath, string branchSide) => reviewTools.GetFileNeighborhoodAsync(filePath, branchSide, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = BoundedReviewContextTools.GetFileNeighborhoodToolName,
                Description =
                    "Get focused branch-specific context around one repository-relative file: owning project/module, nearby tests, config, registration/entry seams, docs/specs, and not-found limitations.",
            });

        var tools = new List<AIFunction>
        {
            getChangedFiles,
            getFileTree,
            getFileContent,
            searchSourceChangedFiles,
            searchTargetRepo,
            searchTargetChangedFiles,
            searchCode,
            searchPaths,
            getRepositoryOverview,
            getFileNeighborhood,
        };

        if (supportsProCursorTools)
        {
            tools.Add(
                AIFunctionFactory.Create(
                    (string question) => reviewTools.AskProCursorKnowledgeAsync(question, cancellationToken),
                    new AIFunctionFactoryOptions
                    {
                        Name = "ask_procursor_knowledge",
                        Description =
                            "Ask ProCursor a repository-aware knowledge question using the current review repository context. Returns sourced results with freshness metadata or an explicit no-result/unavailable status.",
                    }));

            tools.Add(
                AIFunctionFactory.Create(
                    (string symbol, string? queryMode, int? maxRelations) =>
                        reviewTools.GetProCursorSymbolInfoAsync(symbol, queryMode, maxRelations, cancellationToken),
                    new AIFunctionFactoryOptions
                    {
                        Name = "get_procursor_symbol_info",
                        Description =
                            "Ask ProCursor for symbol-aware insight using the current review repository context. Returns definitions plus related references, calls, inheritance, or containment when available.",
                    }));
        }

        // Cross-file structural reference tools, available for ALL languages (registered OUTSIDE the
        // ProCursor gate so they coexist with the C#-only ProCursor symbol tool). Gated on the
        // EnableStructuralReferenceTools kill-switch.
        if (enableStructuralReferenceTools)
        {
            tools.Add(
                AIFunctionFactory.Create(
                    (string symbol, string? branchSide) =>
                        reviewTools.FindReferencesAsync(
                            new SymbolReferenceQuery(symbol, null, string.IsNullOrWhiteSpace(branchSide) ? "source" : branchSide!),
                            cancellationToken),
                    new AIFunctionFactoryOptions
                    {
                        Name = "find_references",
                        Description =
                            "Find confirmed cross-file usage sites of a symbol across the review workspace, for any language. Returns real call/reference sites (file + line) with comment and string matches excluded; bounded with a truncation flag. Prefer this over text search for 'where is this symbol used?'.",
                    }));

            tools.Add(
                AIFunctionFactory.Create(
                    (string symbol, string? branchSide) =>
                        reviewTools.GetDefinitionAsync(
                            new SymbolReferenceQuery(symbol, null, string.IsNullOrWhiteSpace(branchSide) ? "source" : branchSide!),
                            cancellationToken),
                    new AIFunctionFactoryOptions
                    {
                        Name = "get_definition",
                        Description =
                            "Find the definition site(s) of a symbol across the review workspace, for any language. Returns kind, name, file, and 1-based line range for each candidate definition (name-based); bounded with a truncation flag.",
                    }));
        }

        // On-demand linked work item / issue tools. Registered only when the client includes linked items
        // and the kill-switch is on. Fail-soft: each returns empty when the item is missing or inaccessible.
        if (enableLinkedItemTools)
        {
            tools.Add(
                AIFunctionFactory.Create(
                    (string itemKey) => reviewTools.GetLinkedItemDetailsAsync(itemKey, cancellationToken),
                    new AIFunctionFactoryOptions
                    {
                        Name = "get_linked_item_details",
                        Description =
                            "Fetch the structured fields (state, acceptance criteria, and other provider fields) of a work item or issue linked to this pull request. Pass the item key shown in the Linked Work Items / Issues section. Returns empty when the item cannot be found or accessed.",
                    }));

            tools.Add(
                AIFunctionFactory.Create(
                    (string itemKey) => reviewTools.GetLinkedItemDiscussionAsync(itemKey, cancellationToken),
                    new AIFunctionFactoryOptions
                    {
                        Name = "get_linked_item_discussion",
                        Description =
                            "Fetch the discussion/comment thread of a work item or issue linked to this pull request, oldest first. Pass the item key shown in the Linked Work Items / Issues section. Returns empty when there is no discussion or it cannot be accessed.",
                    }));

            tools.Add(
                AIFunctionFactory.Create(
                    (string relatedKey) => reviewTools.ResolveLinkedItemAsync(relatedKey, cancellationToken),
                    new AIFunctionFactoryOptions
                    {
                        Name = "resolve_linked_item",
                        Description =
                            "Resolve a related-link key surfaced on a linked item into a full item summary (type, title, description). Returns empty when the target cannot be found or accessed.",
                    }));
        }

        return tools;
    }

    /// <summary>
    ///     Result shaping for the file-content tool: prefixes every line with its absolute file
    ///     line number ("N | ") so the reviewing model reads anchor line numbers from the
    ///     annotation instead of counting lines. Empty results and the binary/too-large notice
    ///     placeholders pass through unchanged. Numbering relies on every
    ///     <see cref="IReviewContextTools.GetFileContentAsync" /> implementation slicing from
    ///     <c>Math.Max(1, startLine)</c>, which the provider, fixture, and bounded-delegate
    ///     implementations all honor.
    /// </summary>
    internal static string AnnotateFileContentToolResult(string? content, int requestedStartLine)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        if (content.StartsWith("[Binary file", StringComparison.Ordinal) ||
            content.StartsWith("[File too large", StringComparison.Ordinal))
        {
            return content;
        }

        return ReviewDiffProcessor.AnnotateContentWithLineNumbers(content, requestedStartLine);
    }

    private List<AIFunction> WrapToolsForManagedSession(
        IReadOnlyList<AIFunction> tools,
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        int maxToolResultReplayCharacters,
        CancellationToken cancellationToken)
    {
        return tools
            .Select(tool => new RecordingAIFunction(
                tool, logger, maxToolResultReplayCharacters, invocation =>
                    this.RecordManagedToolInvocationAsync(
                        invocation,
                        state,
                        systemContext,
                        cancellationToken)))
            .Cast<AIFunction>()
            .ToList();
    }

    private async Task RecordManagedToolInvocationAsync(
        ToolInvocationTelemetry invocation,
        ReviewLoopState state,
        ReviewSystemContext systemContext,
        CancellationToken cancellationToken)
    {
        state.RecordToolCall(
            invocation.ToolName,
            invocation.ArgumentsJson,
            invocation.BoundedResultJson,
            invocation.StartedAt,
            invocation.CompletedAt,
            invocation.DurationMs,
            invocation.WaitDurationMs,
            invocation.ActiveDurationMs,
            invocation.TimingAvailability,
            invocation.ToolOutcome,
            invocation.PhaseTimings);

        if (systemContext.ActiveProtocolId.HasValue && systemContext.ProtocolRecorder is not null)
        {
            await systemContext.ProtocolRecorder.RecordToolCallAsync(
                systemContext.ActiveProtocolId.Value,
                invocation.ToolName,
                invocation.ArgumentsJson,
                invocation.BoundedResultJson,
                state.Iteration,
                cancellationToken,
                invocation.StartedAt,
                invocation.CompletedAt,
                invocation.DurationMs,
                invocation.WaitDurationMs,
                invocation.ActiveDurationMs,
                invocation.TimingAvailability,
                invocation.ToolOutcome,
                invocation.PhaseTimings,
                invocation.WasBounded ? "Bounded" : null,
                invocation.WasBounded ? invocation.OriginalPayloadTokens : null,
                invocation.WasBounded ? invocation.BoundedPayloadTokens : null,
                invocation.WasBounded ? true : null);
        }
    }

    private async Task<ToolInvocationTelemetry> InvokeToolAsync(
        FunctionCallContent call,
        IReadOnlyList<AIFunction> tools,
        CancellationToken cancellationToken)
    {
        var toolName = call.Name ?? string.Empty;
        var argumentsJson = JsonSerializer.Serialize(call.Arguments);
        var matchingTool = tools.FirstOrDefault(t => t.Name == call.Name);
        if (matchingTool is null)
        {
            var now = DateTimeOffset.UtcNow;
            var resultText = $"[Unknown tool: {call.Name}]";
            return CreateToolInvocationTelemetry(toolName, argumentsJson, resultText, resultText, now, now, 0, ProtocolEventToolOutcomes.Failed, null);
        }

        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        using var timingScope = ToolTimingCollectorContext.BeginCollection();

        try
        {
            AIFunctionArguments? functionArgs = null;
            if (call.Arguments is not null)
            {
                functionArgs = new AIFunctionArguments(call.Arguments);
            }

            var result = await matchingTool.InvokeAsync(functionArgs, cancellationToken);
            var resultText = SerializeToolResult(result);
            var boundedResultText = BoundToolResult(resultText, options.Value.MaxToolResultReplayCharacters);
            return CreateToolInvocationTelemetry(
                toolName,
                argumentsJson,
                resultText,
                boundedResultText,
                startedAt,
                DateTimeOffset.UtcNow,
                stopwatch.ElapsedMilliseconds,
                ProtocolEventToolOutcomes.Succeeded,
                ToolTimingCollectorContext.CaptureSnapshot());
        }
        catch (OperationCanceledException ex)
        {
            LogToolInvocationFailed(logger, toolName, ex);
            var resultText = $"[Tool error: {ex.Message}]";
            return CreateToolInvocationTelemetry(
                toolName,
                argumentsJson,
                resultText,
                resultText,
                startedAt,
                DateTimeOffset.UtcNow,
                stopwatch.ElapsedMilliseconds,
                ProtocolEventToolOutcomes.Cancelled,
                ToolTimingCollectorContext.CaptureSnapshot());
        }
        catch (Exception ex)
        {
            LogToolInvocationFailed(logger, toolName, ex);
            var resultText = $"[Tool error: {ex.Message}]";
            return CreateToolInvocationTelemetry(
                toolName,
                argumentsJson,
                resultText,
                resultText,
                startedAt,
                DateTimeOffset.UtcNow,
                stopwatch.ElapsedMilliseconds,
                ProtocolEventToolOutcomes.Failed,
                ToolTimingCollectorContext.CaptureSnapshot());
        }
    }

    private static ToolInvocationTelemetry CreateToolInvocationTelemetry(
        string toolName,
        string argumentsJson,
        string resultJson,
        string boundedResultJson,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        long durationMs,
        string toolOutcome,
        IReadOnlyList<ProtocolEventPhaseTiming>? phaseTimings)
    {
        var wasBounded = boundedResultJson.Length < resultJson.Length;
        var waitDurationMs = phaseTimings?
            .Where(phase => string.Equals(phase.Name, ProtocolEventToolPhaseNames.RetryBackoff, StringComparison.Ordinal))
            .Sum(phase => phase.DurationMs ?? 0L);
        if (waitDurationMs == 0)
        {
            waitDurationMs = null;
        }

        long? activeDurationMs = waitDurationMs.HasValue
            ? Math.Max(0L, durationMs - waitDurationMs.Value)
            : null;

        return new ToolInvocationTelemetry(
            toolName,
            argumentsJson,
            resultJson,
            boundedResultJson,
            startedAt,
            completedAt,
            durationMs,
            waitDurationMs,
            activeDurationMs,
            ProtocolEventTimingAvailabilities.Captured,
            toolOutcome,
            phaseTimings,
            wasBounded,
            EstimateTokenCount(resultJson),
            EstimateTokenCount(boundedResultJson));
    }

    private static string? GetInputSample(IList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return null;
        }

        return string.Join(
            "\n\n---\n\n",
            messages
                .Select(FormatInputMessage)
                .Where(sample => !string.IsNullOrWhiteSpace(sample)));
    }

    private static string? FormatInputMessage(ChatMessage message)
    {
        if (message.Text is { Length: > 0 } text)
        {
            return $"[{message.Role.Value}]\n{text}";
        }

        var toolResults = message.Contents.OfType<FunctionResultContent>().ToList();
        if (toolResults.Count > 0)
        {
            return $"[{message.Role.Value}]\n" +
                   string.Join("\n---\n", toolResults.Select(r => $"[{r.CallId}]\n{r.Result}"));
        }

        var functionCalls = message.Contents.OfType<FunctionCallContent>().ToList();
        if (functionCalls.Count > 0)
        {
            return $"[{message.Role.Value}]\n" +
                   string.Join(
                       "\n---\n",
                       functionCalls.Select(call =>
                           $"{call.Name ?? "(unknown)"}\n{JsonSerializer.Serialize(call.Arguments)}"));
        }

        return null;
    }

    private static string? GetSystemPrompt(IList<ChatMessage> messages)
    {
        var prompts = messages
            .Where(message => message.Role == ChatRole.System && !string.IsNullOrWhiteSpace(message.Text))
            .Select(message => message.Text!)
            .ToList();

        return prompts.Count > 0
            ? string.Join("\n\n---\n\n", prompts)
            : null;
    }

    private static string? BuildAssistantTurnFingerprint(string text, IReadOnlyList<FunctionCallContent> functionCalls)
    {
        var normalizedText = string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : NormalizeJsonPayload(text);

        if (string.IsNullOrWhiteSpace(normalizedText) && functionCalls.Count == 0)
        {
            return null;
        }

        var toolFingerprint = functionCalls.Count == 0
            ? string.Empty
            : string.Join(
                "|",
                functionCalls.Select(call => $"{call.Name}:{JsonSerializer.Serialize(call.Arguments)}"));

        return $"{normalizedText}\n---tools---\n{toolFingerprint}";
    }

    /// <summary>
    ///     Returns <see langword="true" /> when <paramref name="json" /> is a non-trivial response
    ///     that parsed successfully but with <c>Comments == null</c> (the key is entirely absent,
    ///     indicating the model invented a different schema rather than emitting an empty array).
    ///     Responses of 20 chars or fewer are considered trivially short and skipped.
    ///     Note: <see cref="JsonOptions" /> uses <c>PropertyNameCaseInsensitive = true</c>, so
    ///     PascalCase variants like <c>"Comments"</c> are already handled by the DTO deserializer.
    ///     As a secondary guard, we also scan the raw JSON for any key matching <c>"comments"</c>
    ///     case-insensitively; if found, we trust the DTO result rather than triggering a correction.
    /// </summary>
    private static bool ResponseNeedsSchemaCorrection(string json)
    {
        var normalized = NormalizeJsonPayload(json);
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length <= 20)
        {
            return false;
        }

        try
        {
            var dto = JsonSerializer.Deserialize<AgenticResponseDto>(normalized, JsonOptions);
            if (dto is null || dto.Comments is not null)
            {
                // Either unparseable or Comments was present, possibly empty, which is valid.
                return false;
            }

            // Secondary guard: scan the raw JSON for any "comments"-named key (case-insensitive).
            // This catches alternate casings or key names that the DTO normaliser already handles,
            // preventing a spurious schema-correction call when the field is genuinely present.
            using var doc = JsonDocument.Parse(normalized);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("comments", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            // Unparseable. ParseReviewResult handles and reports the error.
            return false;
        }
    }

    private static bool NeedsFinalResponseRepair(string json)
    {
        var normalized = NormalizeJsonPayload(json);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        if (ResponseNeedsSchemaCorrection(normalized))
        {
            return true;
        }

        try
        {
            JsonSerializer.Deserialize<AgenticResponseDto>(normalized, JsonOptions);
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static bool TryParseAgenticResponse(string json, out AgenticResponseDto? dto)
    {
        dto = null;
        var normalized = NormalizeJsonPayload(json);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        try
        {
            dto = JsonSerializer.Deserialize<AgenticResponseDto>(normalized, JsonOptions);
            return dto?.ConfidenceEvaluations != null;
        }
        catch
        {
            return false;
        }
    }

    // The reads that returned source, each cut to the last line that was present, so the evidence judge can re-read
    // what the reviewer saw.
    private static List<ReviewerFileRead> ToReviewerFileReads(IReadOnlyList<FileReadRecord> fileReads)
    {
        return fileReads
            .Where(read => read.HasContent && read.LastLinePresent >= read.StartLine)
            .Select(read => new ReviewerFileRead(read.NormalizedPath, read.StartLine, Math.Min(read.EndLine, read.LastLinePresent)))
            .Distinct()
            .ToList();
    }

    private static ReviewResult ParseReviewResult(
        string json, IReadOnlyList<FileReadRecord> fileReads, FindingTypeVocabulary vocabulary, ReviewGroupFindingPaths? groupPaths)
    {
        var normalized = NormalizeJsonPayload(json);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new ReviewResult("", new List<ReviewComment>().AsReadOnly()) { GenerationDisposition = ModelGenerationDisposition.InvalidOutput };
        }

        AgenticResponseDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<AgenticResponseDto>(normalized, JsonOptions);
        }
        catch (JsonException) when (groupPaths is not null)
        {
            return new ReviewResult(string.Empty, []) { GenerationDisposition = ModelGenerationDisposition.InvalidOutput };
        }

        if (dto is null || (groupPaths is not null &&
                            (dto.Comments is null || dto.Comments.Any(comment => comment is null || string.IsNullOrWhiteSpace(comment.Message)))))
        {
            return new ReviewResult("", new List<ReviewComment>().AsReadOnly()) { GenerationDisposition = ModelGenerationDisposition.InvalidOutput };
        }

        // Stamp read-grounding from the reads captured during the pass, so the finalization pipeline can enforce
        // the reread rule after the findings are persisted and reloaded for synthesis.
        var comments = new List<ReviewComment>(dto.Comments?.Count ?? 0);
        foreach (var c in dto.Comments ?? [])
        {
            var path = groupPaths is null ? c.FilePath : groupPaths.Resolve(c.FilePath);
            if (groupPaths is not null && path is null)
            {
                return new ReviewResult("", []) { GenerationDisposition = ModelGenerationDisposition.InvalidOutput };
            }

            comments.Add(
                new ReviewComment(
                    path,
                    c.LineNumber,
                    Enum.TryParse<CommentSeverity>(c.Severity, true, out var sev) ? sev : CommentSeverity.Info,
                    c.Message ?? "")
                {
                    SourceReadGrounding = ReviewReadGroundingEvaluator.Classify(path, c.LineNumber, fileReads),
                    RiskAssessment = FindingRiskAssessmentParser.ParseProperties(c.AdditionalProperties),
                    FindingClassification = FindingTypeClassificationParser.ParseProperties(c.AdditionalProperties, vocabulary),
                    SuggestedFix = ReviewSuggestedFixValidator.ParseProperties(c.AdditionalProperties),
                });
        }

        return new ReviewResult(dto.Summary ?? "", comments.AsReadOnly())
        {
            GenerationDisposition = dto.Comments is not null && dto.Comments.All(comment => comment is not null && !string.IsNullOrWhiteSpace(comment.Message))
                ? ModelGenerationDisposition.Completed
                : ModelGenerationDisposition.InvalidOutput,
        };
    }

    private static string NormalizeJsonPayload(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        var trimmed = StripMarkdownFence(json.Trim());
        var firstBrace = trimmed.IndexOf('{');
        if (firstBrace > 0)
        {
            trimmed = trimmed[firstBrace..].TrimStart();
        }

        return TryExtractFirstJsonValue(trimmed, out var payload)
            ? payload
            : trimmed;
    }

    private static string StripMarkdownFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal))
        {
            return text;
        }

        var firstNewline = text.IndexOf('\n');
        if (firstNewline >= 0)
        {
            text = text[(firstNewline + 1)..];
        }
        else
        {
            var braceStart = text.IndexOf('{');
            if (braceStart >= 0)
            {
                text = text[braceStart..];
            }
        }

        var closingFence = text.LastIndexOf("```", StringComparison.Ordinal);
        if (closingFence >= 0)
        {
            text = text[..closingFence];
        }

        return text.Trim();
    }

    private static bool TryExtractFirstJsonValue(string text, out string payload)
    {
        payload = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes);
            if (!reader.Read())
            {
                return false;
            }

            using var document = JsonDocument.ParseValue(ref reader);
            payload = document.RootElement.GetRawText();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ReviewLoopMetrics BuildLoopMetrics(ReviewLoopState state)
    {
        string? toolCallsJson = null;
        if (state.ToolCallHistory.Count > 0)
        {
            toolCallsJson = JsonSerializer.Serialize(state.ToolCallHistory, JsonOptions);
        }

        string? confidenceJson = null;
        if (state.ConfidenceSnapshots.Count > 0)
        {
            var allScores = state.ConfidenceSnapshots.SelectMany(s => s.Scores).ToList();
            confidenceJson = JsonSerializer.Serialize(allScores, JsonOptions);
        }

        int? finalConfidence = null;
        if (state.ConfidenceSnapshots.Count > 0)
        {
            var lastSnapshot = state.ConfidenceSnapshots[^1];
            if (lastSnapshot.Scores.Count > 0)
            {
                finalConfidence = (int)lastSnapshot.Scores.Average(s => s.Score);
            }
        }

        var turnsJson = state.TurnHistory.Count > 0
            ? JsonSerializer.Serialize(state.TurnHistory, JsonOptions)
            : null;
        var fallbacksJson = state.Session.Fallbacks.Count > 0
            ? JsonSerializer.Serialize(state.Session.Fallbacks, JsonOptions)
            : null;

        return new ReviewLoopMetrics(
            state.ToolCallCount,
            toolCallsJson,
            confidenceJson,
            finalConfidence,
            state.TotalInputTokens,
            state.TotalOutputTokens,
            state.Iteration,
            state.Session.Mode,
            turnsJson,
            fallbacksJson,
            state.Session.ContinuationHandle?.ProviderSessionId,
            state.Session.ContinuationHandle?.ProviderResponseId,
            state.Session.ActivePromptMode,
            state.TotalCachedInputTokens,
            state.TotalCacheWriteTokens,
            state.TotalReasoningTokens,
            state.ObservedCacheUsageDetails);
    }

    [LoggerMessage(
        Level = LogLevel.Trace,
        Message =
            "Agentic review loop started for PR#{PrId} iteration {IterationId} (max iterations: {MaxIterations})")]
    private static partial void LogReviewLoopStarted(ILogger logger, int prId, int iterationId, int maxIterations);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Review loop iteration {Iteration}/{MaxIterations}")]
    private static partial void LogIterationStarted(ILogger logger, int iteration, int maxIterations);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "AI requested {ToolCallCount} tool call(s) at iteration {Iteration}")]
    private static partial void LogToolCallsReceived(ILogger logger, int toolCallCount, int iteration);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Confidence snapshot recorded at iteration {Iteration} with {ScoreCount} score(s)")]
    private static partial void LogConfidenceSnapshot(ILogger logger, int iteration, int scoreCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Review loop complete at iteration {Iteration} (threshold met: {ThresholdMet}, loop_complete flag: {LoopComplete})")]
    private static partial void LogLoopComplete(ILogger logger, int iteration, bool thresholdMet, bool loopComplete);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Agentic review loop finished for PR#{PrId} after {Iterations} iteration(s) and {ToolCallCount} tool call(s)")]
    private static partial void LogReviewLoopFinished(ILogger logger, int prId, int iterations, int toolCallCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool invocation failed for tool '{ToolName}'")]
    private static partial void LogToolInvocationFailed(ILogger logger, string toolName, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Agentic review loop for PR#{PrId} hit iteration limit at {Iteration} without a text response — forcing final review call")]
    private static partial void LogForcingFinalReview(ILogger logger, int prId, int iteration);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Agentic review loop for PR#{PrId} repeated an earlier assistant response at iteration {Iteration}; using the latest response")]
    private static partial void LogRepeatedAssistantTurn(ILogger logger, int prId, int iteration);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Agentic review for PR#{PrId} at iteration {Iteration} returned wrong schema (comments key absent) — injecting schema-correction call")]
    private static partial void LogForcingSchemaCorrection(ILogger logger, int prId, int iteration);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Provider-managed agent session downgraded at iteration {Iteration}: {Reason}")]
    private static partial void LogProviderManagedSessionDowngraded(ILogger logger, int iteration, string reason);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Context budget: skipped review of {FilePath} — estimated {EstimatedTokens} input tokens exceed the {InputBudget}-token budget")]
    private static partial void LogContextBudgetFileSkipped(ILogger logger, string filePath, int estimatedTokens, int inputBudget);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Context budget: degraded review of {FilePath} to diff-only — estimated {EstimatedTokens} input tokens exceed the {InputBudget}-token budget")]
    private static partial void LogContextBudgetFileDegraded(ILogger logger, string filePath, int estimatedTokens, int inputBudget);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Context budget: trimmed tool history for {FilePath} at iteration {Iteration} ({TokensBefore} -> {TokensAfter} tokens)")]
    private static partial void LogContextBudgetTrimmed(ILogger logger, string filePath, int iteration, int tokensBefore, int tokensAfter);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Using MaxIterationsOverride={MaxIterationsOverride} for file {FilePath} (PR#{PrId})")]
    private static partial void LogMaxIterationsOverride(
        ILogger logger,
        int maxIterationsOverride,
        string filePath,
        int prId);

    private sealed record AgenticResponseDto(
        [property: JsonConverter(typeof(FlexibleStringConverter))]
        string? Summary,
        List<ReviewCommentDto>? Comments,
        [property: JsonConverter(typeof(LenientConfidenceListConverter))]
        List<ConfidenceEvaluationDto>? ConfidenceEvaluations,
        bool LoopComplete,
        bool? InvestigationComplete); // null = absent = treated as complete (backward compat)

    private sealed record ReviewCommentDto(string? FilePath, int? LineNumber, string? Severity, string? Message)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
    }

    private sealed record ConfidenceEvaluationDto(
        string? Concern,
        [property: JsonConverter(typeof(FlexibleIntConverter))]
        int Confidence);

    /// <summary>
    ///     Tolerates <c>"summary"</c> being a JSON string, array of strings, or any other
    ///     token type (e.g. an object).  Arrays are joined with double newlines; objects
    ///     and other non-string tokens are serialised back to their raw JSON text.
    /// </summary>
    private sealed class FlexibleStringConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return reader.TokenType switch
            {
                JsonTokenType.Null => null,
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.StartArray => ReadArrayAsString(ref reader),
                _ => ReadRawAsString(ref reader),
            };
        }

        private static string ReadArrayAsString(ref Utf8JsonReader reader)
        {
            var items = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    items.Add(reader.GetString() ?? string.Empty);
                }
                else
                {
                    // Nested array or object. Skip the whole value.
                    reader.Skip();
                }
            }

            return string.Join("\n\n", items);
        }

        private static string ReadRawAsString(ref Utf8JsonReader reader)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return doc.RootElement.GetRawText();
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStringValue(value);
            }
        }
    }

    /// <summary>
    ///     Tolerates <c>"confidence"</c> being a JSON number or a string-encoded number (e.g. <c>"85"</c>).
    ///     String values that cannot be parsed as an integer are treated as 0.
    /// </summary>
    private sealed class FlexibleIntConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number)
            {
                return reader.TryGetInt32(out var n) ? n : (int)reader.GetDouble();
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString() ?? "";
                // Trim trailing % or other decoration the model might add (e.g. "85%")
                s = s.TrimEnd('%').Trim();
                return int.TryParse(s, out var parsed) ? parsed : 0;
            }

            // Null or any other token. Skip and return 0.
            reader.Skip();
            return 0;
        }

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
        {
            writer.WriteNumberValue(value);
        }
    }

    /// <summary>
    ///     Deserializes a JSON array of <see cref="ConfidenceEvaluationDto" /> objects while
    ///     tolerating elements that are not objects (e.g. plain strings like <c>"correctness: 85"</c>).
    ///     Non-object elements are silently skipped so the rest of the array is still usable.
    /// </summary>
    private sealed class LenientConfidenceListConverter : JsonConverter<List<ConfidenceEvaluationDto>?>
    {
        public override List<ConfidenceEvaluationDto>? Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                reader.Skip();
                return null;
            }

            var list = new List<ConfidenceEvaluationDto>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    var item = JsonSerializer.Deserialize<ConfidenceEvaluationDto>(ref reader, options);
                    if (item is not null)
                    {
                        list.Add(item);
                    }
                }
                else
                {
                    // String, number, nested array and so on. Skip the whole value.
                    reader.Skip();
                }
            }

            return list;
        }

        public override void Write(
            Utf8JsonWriter writer,
            List<ConfidenceEvaluationDto>? value,
            JsonSerializerOptions options)
        {
            JsonSerializer.Serialize(writer, value, options);
        }
    }

    private sealed class RecordingAIFunction(
        AIFunction inner,
        ILogger logger,
        int maxToolResultReplayCharacters,
        Func<ToolInvocationTelemetry, Task> onInvoked) : AIFunction
    {
        public override MethodInfo? UnderlyingMethod => inner.UnderlyingMethod;

        public override JsonSerializerOptions JsonSerializerOptions => inner.JsonSerializerOptions;

        public override JsonElement JsonSchema => inner.JsonSchema;

        public override JsonElement? ReturnJsonSchema => inner.ReturnJsonSchema;

        public override string Name => inner.Name;

        public override string Description => inner.Description;

        public override IReadOnlyDictionary<string, object?> AdditionalProperties => inner.AdditionalProperties;

        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            var argumentsJson = JsonSerializer.Serialize(
                arguments.ToDictionary(argument => argument.Key, argument => argument.Value),
                JsonOptions);
            var startedAt = DateTimeOffset.UtcNow;
            var stopwatch = Stopwatch.StartNew();
            using var timingScope = ToolTimingCollectorContext.BeginCollection();

            try
            {
                var result = await inner.InvokeAsync(arguments, cancellationToken);
                var resultJson = SerializeToolResult(result);
                var boundedResultJson = BoundToolResult(resultJson, maxToolResultReplayCharacters);
                await onInvoked(
                    CreateToolInvocationTelemetry(
                        this.Name,
                        argumentsJson,
                        resultJson,
                        boundedResultJson,
                        startedAt,
                        DateTimeOffset.UtcNow,
                        stopwatch.ElapsedMilliseconds,
                        ProtocolEventToolOutcomes.Succeeded,
                        ToolTimingCollectorContext.CaptureSnapshot()));
                return boundedResultJson;
            }
            catch (OperationCanceledException ex)
            {
                LogToolInvocationFailed(logger, this.Name, ex);
                var errorResult = $"[Tool error: {ex.Message}]";
                await onInvoked(
                    CreateToolInvocationTelemetry(
                        this.Name,
                        argumentsJson,
                        errorResult,
                        errorResult,
                        startedAt,
                        DateTimeOffset.UtcNow,
                        stopwatch.ElapsedMilliseconds,
                        ProtocolEventToolOutcomes.Cancelled,
                        ToolTimingCollectorContext.CaptureSnapshot()));
                return errorResult;
            }
            catch (Exception ex)
            {
                LogToolInvocationFailed(logger, this.Name, ex);
                var errorResult = $"[Tool error: {ex.Message}]";
                await onInvoked(
                    CreateToolInvocationTelemetry(
                        this.Name,
                        argumentsJson,
                        errorResult,
                        errorResult,
                        startedAt,
                        DateTimeOffset.UtcNow,
                        stopwatch.ElapsedMilliseconds,
                        ProtocolEventToolOutcomes.Failed,
                        ToolTimingCollectorContext.CaptureSnapshot()));
                return errorResult;
            }
        }
    }

    private sealed record ToolInvocationTelemetry(
        string ToolName,
        string ArgumentsJson,
        string ResultJson,
        string BoundedResultJson,
        DateTimeOffset StartedAt,
        DateTimeOffset? CompletedAt,
        long? DurationMs,
        long? WaitDurationMs,
        long? ActiveDurationMs,
        string TimingAvailability,
        string ToolOutcome,
        IReadOnlyList<ProtocolEventPhaseTiming>? PhaseTimings,
        bool WasBounded,
        int OriginalPayloadTokens,
        int BoundedPayloadTokens);
}
