// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.Ai.Providers.Resilience;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Services;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>How the run of a turn ended for the worker.</summary>
public enum ChatTurnRunOutcome
{
    /// <summary>The turn ended as completed, stopped or failed, or the worker found it gone at its last write.</summary>
    Ended = 0,

    /// <summary>The worker lost the lease or the turn is deleted, so the run wrote nothing more.</summary>
    LeaseLost = 1,

    /// <summary>The instance stops, so the worker hands the turn back to the queue.</summary>
    Interrupted = 2,
}

/// <summary>The signals that end the run of a turn.</summary>
/// <param name="LeaseLost">Signalled when the worker no longer holds the lease or the turn is deleted.</param>
/// <param name="StopRequested">Signalled when the user stops the turn.</param>
/// <param name="HostStopping">Signalled when the instance stops.</param>
public sealed record ChatTurnRunSignals(CancellationToken LeaseLost, CancellationToken StopRequested, CancellationToken HostStopping);

/// <summary>Runs a claimed turn for the worker.</summary>
public interface IChatTurnRunner
{
    /// <summary>Runs the turn until it ends, the worker loses the lease or the instance stops.</summary>
    /// <param name="claim">The claim of the worker.</param>
    /// <param name="signals">The signals that end the run.</param>
    Task<ChatTurnRunOutcome> RunAsync(ChatTurnClaim claim, ChatTurnRunSignals signals);
}

/// <summary>Answers the message of a turn: calls the model, runs the read tools that the model asks for, and stores the answer.</summary>
/// <remarks>
///     <para>
///         A queued turn can wait for a slot or through an outage, so the runner checks at the claim again whether the turn
///         is allowed: the license, the chat policy of the tenant, the role of the user, the hard caps of the budget and the
///         permission of the model. A refused check ends the turn as failed without a model call. The same applies when the
///         selected agent or the selected skill is not available any more and when the instructions, the tools and the message
///         are longer than the context of the model.
///     </para>
///     <para>
///         The instructions, the agent and the skills come from the versions that the turn stored when it was queued. Another
///         worker that continues the turn therefore sends the same system prompt.
///     </para>
///     <para>
///         The runner writes <c>turn.started</c> or, for a continued turn, <c>turn.resumed</c>, and calls the model with
///         <see cref="ChatPrompt" /> and the tools of <see cref="IChatToolProvider" />. While the model asks for tools, the
///         runner runs them in their order, stores the step as a whole and calls the model again. The text that the model
///         writes without a tool call is the answer. The model answers with the reasoning level that the turn stored when
///         it was queued. A continued turn starts after its last stored step and repeats the interrupted step, and the
///         repeated model call costs its tokens again.
///     </para>
///     <para>
///         <see cref="ChatTurnOptions" /> limits the tool calls, the model calls and the input tokens of a turn across all of
///         its runs. At a limit, the runner asks the model once more with the tools declared and forbidden, so the
///         model answers from the results that it has, and the end of the turn carries the limit. The same call follows when
///         the model returns an empty answer after a tool step. The time limit counts from the first start and stops the
///         turn with the text that the model wrote until then.
///     </para>
///     <para>
///         Each run opens the monthly caps of the client and the tenant and the execution of the turn through
///         <see cref="ChatExecutionScopes" />. A reached soft cap leads to one event <c>notice</c> per run. When the spend
///         reaches a hard cap or the execution authority stops the turn, the next model call is refused, and the turn fails
///         with <c>budget_exhausted</c> or <c>execution_stopped</c>. Its stored steps stay in the conversation.
///     </para>
///     <para>
///         When the driver of the model supports streaming, the runner streams the answer and writes its text through
///         <see cref="ChatTurnTextBatcher" /> in events of at most 4,000 characters per 250 milliseconds. The end of the turn
///         writes the text that is still pending before the final event. For a driver without streaming, the runner calls
///         <c>GetResponseAsync</c> and the end of the step or of the turn writes the text of the model call.
///     </para>
///     <para>
///         When the model answers, the runner records the tokens and the cost of the call in the turn and in the daily usage
///         sample of the client before it writes anything else, because the provider charged the call whether or not the
///         worker can still store the answer. The record is one transaction, and the runner repeats it up to
///         <see cref="MaxRecordAttempts" /> times when it fails.
///     </para>
///     <para>
///         A provider reports the usage of a streamed answer at the end of the stream. When a stop, a lost lease, a stop of
///         the instance or a failure after the first text ends the stream before that, the provider has still charged the
///         tokens that it read and wrote, so the runner records the call with an estimate: the input tokens of the request
///         and the output tokens of the streamed text, counted by <see cref="IChatTokenEstimator" />. The record marks the
///         cost as approximate, so the turn, the event <c>usage</c> and the daily usage sample that the budget reads show an
///         approximate cost. A stopped turn also stores the estimate in its answer. A call that still waited for the throttle of its
///         connection or for its next attempt is not recorded.
///     </para>
///     <para>
///         A lost lease ends the run without a further write. A stop ends the turn as stopped and stores the text that the
///         model streamed until then. A call without streaming returns no text before its answer, so a stop during that call
///         stores a stopped answer without text. A stop of the instance ends the run without a further write, so the worker
///         hands the turn back, and the worker that continues the turn reports the discarded message in
///         <c>turn.resumed</c>.
///     </para>
///     <para>
///         The end of a turn goes to the metrics, to the span of the run and to the audit log as
///         <c>user.chat_turn_completed</c>. A run that called the model and then lost the turn also writes the audit event,
///         because the deletion of the conversation removes every other record of the data that went to the AI provider.
///     </para>
/// </remarks>
public sealed partial class ChatTurnRunner(
    ChatAvailabilityService availability,
    ChatBudgetCheck budget,
    ChatExecutionScopes scopes,
    IAiRuntimeResolver runtimes,
    IChatConversationStore conversations,
    IChatTurnEventWriter writer,
    IChatToolProvider toolProvider,
    ChatDefinitionCatalog definitions,
    IOptions<ChatTurnOptions> options,
    ILogger<ChatTurnRunner> logger,
    IChatTokenEstimator tokenEstimator,
    TimeProvider? time = null,
    ChatTelemetry? telemetry = null,
    IUserAccountAuditLog? audit = null) : IChatTurnRunner
{
    /// <summary>How often the runner tries to record a model call that answered.</summary>
    public const int MaxRecordAttempts = 3;

    // A timer accepts at most 49 days. A longer time limit of the installation ends a run after this time at the earliest.
    private static readonly TimeSpan LongestTimer = TimeSpan.FromDays(30);

    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<ChatTurnRunOutcome> RunAsync(ChatTurnClaim claim, ChatTurnRunSignals signals)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(signals);
        using var expiry = this.StartTimeLimit(claim);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(signals.LeaseLost, signals.StopRequested, signals.HostStopping, expiry.Token);
        var run = new Run(claim, signals, expiry.Token, linked.Token);
        using var span = ChatTelemetry.StartTurn(claim);
        using var running = telemetry?.TurnRunning(claim);
        try
        {
            var outcome = await this.RunToEndAsync(run).ConfigureAwait(false);
            this.Report(run, outcome, span);
            return outcome;
        }
        catch (Exception ex)
        {
            span?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            throw;
        }
    }

    private async Task<ChatTurnRunOutcome> RunToEndAsync(Run run)
    {
        try
        {
            return await this.RunCoreAsync(run).ConfigureAwait(false);
        }
        catch (Exception ex) when (run.Cancelled.IsCancellationRequested)
        {
            if (ex is ProviderCallNotSentException)
            {
                // The call waited for the throttle of the connection or for its next attempt, so no call is to be recorded.
                run.Answer.Runtime = null;
            }

            // A cancelled stream can end with a transport error in place of a cancellation, so every failure after a
            // signal of the run counts as the end that the signal asks for.
            return await this.EndCancelledAsync(run).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogTurnFailed(logger, run.Claim.TurnId, ex);
            await this.RecordFailedStreamAsync(run).ConfigureAwait(false);
            return await this.FailAsync(run, ChatCodes.InternalError, ChatCodes.InternalErrorMessage).ConfigureAwait(false);
        }
    }

    // Reports the end of the run to the metrics, the span and the audit log.
    private void Report(Run run, ChatTurnRunOutcome outcome, Activity? span)
    {
        var claim = run.Claim;
        var end = outcome == ChatTurnRunOutcome.Ended ? run.End : null;
        var name = end is not null ? ChatTelemetry.Name(end.Status) : outcome == ChatTurnRunOutcome.Interrupted ? "interrupted" : ChatTurnAudit.Lost;
        span?
            .SetTag("chat.conversation.kind", run.ConversationKind)
            .SetTag("chat.turn.model_calls", run.Totals.ModelCalls)
            .SetTag("chat.turn.tool_calls", run.Totals.ToolCalls)
            .SetTag("chat.turn.outcome", name)
            .SetTag("chat.turn.limit", end?.Limit)
            .SetTag("chat.turn.stop_reason", end?.StopReason)
            .SetTag("chat.turn.error_code", end?.ErrorCode);
        if (end is { Status: ChatTurnStatus.Failed })
        {
            span?.SetStatus(ActivityStatusCode.Error, end.ErrorCode);
        }

        if (end is not null)
        {
            telemetry?.TurnEnded(end.Status, this.Clock.GetUtcNow() - claim.StartedAt);
        }

        if (end is not null || (outcome == ChatTurnRunOutcome.LeaseLost && run.CalledModel))
        {
            audit?.ChatTurnCompleted(
                new ChatTurnAudit(
                    claim.UserId,
                    claim.ClientId,
                    claim.ConversationId,
                    claim.TurnId,
                    claim.Model,
                    name,
                    run.Totals,
                    ChatTurnAudit.CountRefused(claim.TurnId, run.ToolResults),
                    ChatTurnAudit.RepositoriesOf(run.ToolResults),
                    claim.Definitions));
        }
    }

    private DateTimeOffset EndOf(ChatTurnClaim claim) => claim.StartedAt + options.Value.MaxTurnDuration;

    private CancellationTokenSource StartTimeLimit(ChatTurnClaim claim)
    {
        var remaining = this.EndOf(claim) - this.Clock.GetUtcNow();
        return new CancellationTokenSource(remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < LongestTimer ? remaining : LongestTimer, this.Clock);
    }

    private async Task<ChatTurnRunOutcome> RunCoreAsync(Run run)
    {
        var claim = run.Claim;
        var ct = run.Cancelled;
        if (claim.StopRequested)
        {
            return await this.FinishAsync(run, ChatTurnEnd.Stopped(run.Answer.MessageId, string.Empty, claim.Model, ChatTurnStopReasons.User))
                .ConfigureAwait(false);
        }

        var access = await availability.CheckAccessAsync(claim.ClientId, claim.UserId, ct).ConfigureAwait(false);
        if (access is null)
        {
            // The client is deleted, and its conversations with it.
            return ChatTurnRunOutcome.LeaseLost;
        }

        if (access.Code is { } refused)
        {
            // A user without a membership lost the role, so the failure carries the code of a lost role.
            return refused is ChatCodes.MembershipRequired or ChatCodes.ChatRole
                ? await this.FailAsync(run, ChatCodes.ChatRole, ChatCodes.ChatRoleMessage).ConfigureAwait(false)
                : await this.FailAsync(run, refused, access.Message!).ConfigureAwait(false);
        }

        run.Budget = await budget.OpenAsync(claim.ClientId, claim.TurnId, ct).ConfigureAwait(false);
        if (ChatBudgetCheck.IsHardCapReached(run.Budget))
        {
            return await this.FailAsync(run, ChatCodes.BudgetExhausted, ChatCodes.BudgetExhaustedMessage).ConfigureAwait(false);
        }

        IResolvedAiChatRuntime runtime;
        try
        {
            runtime = await runtimes.ResolveChatRuntimeForUseAsync(
                    claim.ClientId,
                    claim.Model.ConfiguredModelId,
                    ClientAiModelUse.Chat,
                    new AiReasoningLevelOverride(claim.ReasoningLevel),
                    ct)
                .ConfigureAwait(false);
        }
        catch (ChatModelNotAllowedException)
        {
            return await this.FailAsync(run, ChatCodes.ModelNotAllowed, ChatCodes.ModelNotAllowedMessage).ConfigureAwait(false);
        }
        catch (ChatUnlicensedException ex)
        {
            return await this.FailAsync(run, ChatCodes.ChatUnlicensed, ex.Message).ConfigureAwait(false);
        }

        var (setup, unavailable) = await definitions.ReadAsync(claim.Definitions, ct).ConfigureAwait(false);
        if (setup is null)
        {
            return await this.FailAsync(run, unavailable!.Code!, unavailable.Message).ConfigureAwait(false);
        }

        var conversation = await conversations.GetAsync(claim.UserId, claim.ClientId, claim.ConversationId, ct).ConfigureAwait(false);
        if (conversation is null)
        {
            // The store returns no conversation when the user lost the role after the check above or deleted the
            // conversation. The end is written under the lease and needs the conversation, so it ends an existing turn with
            // the lost role and refuses the end of a deleted one, which counts as a lost lease.
            return await this.FailAsync(run, ChatCodes.ChatRole, ChatCodes.ChatRoleMessage).ConfigureAwait(false);
        }

        if (!await writer.StartAsync(claim, run.Answer.MessageId, run.Signals.LeaseLost).ConfigureAwait(false))
        {
            return ChatTurnRunOutcome.LeaseLost;
        }

        run.ConversationKind = conversation.Conversation.Kind == ChatConversationKind.PullRequest ? "pull_request" : "general";
        run.ToolResults.AddRange(
            conversation.Messages.Where(message => message.Content.ToolResult is not null).Select(message => (message.TurnId, message.Content.ToolResult!)));
        var pullRequest = conversation.Conversation.PullRequest;
        using var opened = await toolProvider.OpenAsync(
                new ChatToolContext(access.Client, claim.UserId, access.Role ?? ClientRole.ClientUser, pullRequest, this.EndOf(claim), setup), ct)
            .ConfigureAwait(false);

        // Between two runs of the turn, an administrator can delete the last instruction or skill that a tool returns. Some
        // providers refuse a call in the history whose tool the request does not declare, so the tool stays declared.
        var declared = opened.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var removed = conversation.Messages.Where(message => message.TurnId == claim.TurnId)
            .SelectMany(message => message.Content.ToolCalls ?? [])
            .Select(call => call.Name)
            .Where(declared.Add)
            .Select(ChatTool.Removed)
            .ToList();
        var tools = opened with { Tools = [.. opened.Tools, .. removed] };
        var tokenizer = runtime.Model.TokenizerName;
        var prompt = new ChatPrompt(
            ChatSystemPrompt.Build(access.Client, pullRequest, opened, setup),
            conversation.Messages,
            claim.TurnId,
            claim.UserMessageId,
            [.. tools.Tools.Select(tool => tool.Function)],
            tools.RepositoryKeys,
            text => tokenEstimator.EstimateTokens(tokenizer, text),
            setup.SelectedSkill);
        var inputBudget = ChatPrompt.InputBudget(runtime.Model.MaxInputTokens, runtime.Model.MaxContextTokens);
        if (prompt.RequiredTokens > inputBudget)
        {
            return await this.FailAsync(
                    run,
                    ChatCodes.InstructionsTooLong,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{ChatCodes.InstructionsTooLongMessage} The instructions, the tools and the message need about {prompt.RequiredTokens:N0} tokens, and the model has room for {inputBudget:N0} besides its answer."))
                .ConfigureAwait(false);
        }

        using var handle = scopes.Begin(claim, run.Budget);
        return await this.AnswerAsync(run, runtime, prompt, tools).ConfigureAwait(false);
    }

    // Calls the model until it answers without a tool call.
    private async Task<ChatTurnRunOutcome> AnswerAsync(Run run, IResolvedAiChatRuntime runtime, ChatPrompt prompt, ChatToolSet tools)
    {
        var executor = new ChatToolExecutor(tools.Tools, options.Value.MaxToolResultCharacters, run.Claim.TurnId, logger);
        var inputBudget = ChatPrompt.InputBudget(runtime.Model.MaxInputTokens, runtime.Model.MaxContextTokens);
        var answeredEmpty = false;
        while (true)
        {
            run.Cancelled.ThrowIfCancellationRequested();
            var limit = this.ReachedLimit(run.Totals);
            var withoutTools = limit is not null || answeredEmpty;
            var request = prompt.Fit(inputBudget);
            if ((request.Cut && !await this.NotifyAsync(run, ChatCodes.ContextCut, ChatCodes.ContextCutMessage).ConfigureAwait(false))
                || (ChatBudgetCheck.IsSoftCapReached(run.Budget)
                    && !await this.NotifyAsync(run, ChatCodes.BudgetSoftCap, ChatCodes.BudgetSoftCapMessage).ConfigureAwait(false)))
            {
                return ChatTurnRunOutcome.LeaseLost;
            }

            var (response, ended) = await this.CallModelAsync(run, runtime, request, CallOptions(tools, withoutTools)).ConfigureAwait(false);
            if (response is null)
            {
                return ended;
            }

            var callUsage = await this.RecordModelCallAsync(run, runtime, this.UsageOf(run, runtime, request, response)).ConfigureAwait(false);

            // A model that ignores the ban on tools gets no further step, so the turn ends.
            List<FunctionCallContent> calls = withoutTools
                ? []
                : [.. response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>()];
            if (calls.Count > 0)
            {
                if (await this.RunToolsAsync(run, executor, response, calls, callUsage).ConfigureAwait(false) is not { } step)
                {
                    return ChatTurnRunOutcome.LeaseLost;
                }

                prompt.AddStep(step);
                run.Answer = new ChatTurnAnswer(step.NextMessageId);
                continue;
            }

            var (text, textCut) = TextOf(run.Answer, response);
            if (!withoutTools && text.Length == 0 && prompt.StepCount > 0)
            {
                answeredEmpty = true;
                run.Answer = new ChatTurnAnswer(run.Answer.MessageId);
                continue;
            }

            var end = ChatTurnEnd.Completed(run.Answer.MessageId, text, run.Claim.Model, callUsage, textCut ? ChatTurnLimits.Output : limit);
            return await this.FinishAsync(run, end with { WrittenCharacters = run.Answer.WrittenCharacters }).ConfigureAwait(false);
        }
    }

    // The limit of the input tokens of a turn counts every call, so a response without a usage counts with an estimate.
    private AiTokenUsage UsageOf(Run run, IResolvedAiChatRuntime runtime, ChatPromptRequest request, ChatResponse response)
    {
        if (response.Usage is not null && AiTokenUsageExtractor.FromResponse(response) is var reported && HasTokens(reported))
        {
            return reported;
        }

        var calls = string.Concat(
            response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>()
                .Select(call => call.Name + JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>())));
        return this.EstimateTokens(
            runtime,
            request.Tokens,
            count => (run.Answer.Batcher?.EstimateOutputTokens(count) ?? count(response.Text)) + count(calls));
    }

    private static bool HasTokens(AiTokenUsage usage) =>
        usage is not { InputTokens: <= 0, OutputTokens: <= 0, CachedInputTokens: <= 0, CacheWriteTokens: <= 0, ReasoningTokens: <= 0 };

    // Writes a notice once per run. Returns false when the worker lost the lease.
    private async Task<bool> NotifyAsync(Run run, string code, string message) =>
        !run.Notices.Add(code)
        || await writer.AppendAsync(run.Claim.Lease, [ChatTurnEvents.Notice(code, message)], run.Signals.LeaseLost).ConfigureAwait(false);

    // The limit that forbids further tool calls, or null. The last model call of the turn is the one for the answer.
    private string? ReachedLimit(ChatTurnTotals totals)
    {
        var limits = options.Value;
        return totals.ToolCalls >= limits.MaxToolCallsPerTurn ? ChatTurnLimits.ToolCalls
            : totals.ModelCalls >= limits.MaxModelCallsPerTurn - 1 ? ChatTurnLimits.ModelCalls
            : totals.InputTokens >= limits.MaxInputTokensPerTurn ? ChatTurnLimits.InputTokens
            : null;
    }

    // A provider refuses a request whose messages hold tool calls when the request declares no tools, so the call without
    // tools declares and forbids them.
    private static ChatOptions CallOptions(ChatToolSet tools, bool withoutTools) =>
        tools.Tools.Count == 0
            ? new ChatOptions()
            : new ChatOptions
            {
                Tools = [.. tools.Tools.Select(tool => tool.Function)],
                ToolMode = withoutTools ? ChatToolMode.None : null,
            };

    // Returns the answer of the model, or null with the outcome of the run when the call ended the turn.
    private async Task<(ChatResponse? Response, ChatTurnRunOutcome Ended)> CallModelAsync(
        Run run,
        IResolvedAiChatRuntime runtime,
        ChatPromptRequest request,
        ChatOptions callOptions)
    {
        var ct = run.Cancelled;
        run.CalledModel = true;
        try
        {
            if (runtime.Capabilities is not { SupportsStreaming: true })
            {
                return (await runtime.ChatClient.GetResponseAsync(request.Messages, callOptions, ct).ConfigureAwait(false), default);
            }

            var answer = run.Answer;
            answer.Batcher = this.CreateBatcher(run);
            answer.Runtime = runtime;
            answer.RequestTokens = request.Tokens;
            var streamed = await answer.Batcher.ReadAsync(runtime.ChatClient.GetStreamingResponseAsync(request.Messages, callOptions, ct), ct)
                .ConfigureAwait(false);
            if (streamed is null)
            {
                // A write of the text found the lease lost, so the batcher stopped reading the stream before its end.
                await this.RecordEndedStreamAsync(run).ConfigureAwait(false);
            }

            return (streamed, ChatTurnRunOutcome.LeaseLost);
        }
        catch (ProviderCallFailedException ex) when (!ct.IsCancellationRequested)
        {
            await this.RecordFailedStreamAsync(run).ConfigureAwait(false);
            return (null, await this.FailProviderAsync(run, ex).ConfigureAwait(false));
        }
        catch (BudgetHardCapReachedException) when (!ct.IsCancellationRequested)
        {
            return (null, await this.FailAsync(run, ChatCodes.BudgetExhausted, ChatCodes.BudgetExhaustedMessage).ConfigureAwait(false));
        }
        catch (ExecutionStoppedException ex) when (!ct.IsCancellationRequested)
        {
            return (null, await this.FailAsync(run, ChatCodes.ExecutionStopped, $"{ChatCodes.ExecutionStoppedMessage} {ex.StopMessage}").ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The call timed out without a signal of the run.
            await this.RecordFailedStreamAsync(run).ConfigureAwait(false);
            return (null, await this.FailAsync(run, ChatCodes.ModelUnavailable, ChatCodes.ModelUnavailableMessage).ConfigureAwait(false));
        }
    }

    // Runs the tool calls of an answer in their order and stores the step. Returns null when the worker lost the lease.
    private async Task<ChatTurnStep?> RunToolsAsync(
        Run run,
        ChatToolExecutor executor,
        ChatResponse response,
        IReadOnlyList<FunctionCallContent> calls,
        ChatTurnUsage callUsage)
    {
        var answer = run.Answer;
        if (answer.Batcher is null)
        {
            answer.Batcher = this.CreateBatcher(run);
            if (!await answer.Batcher.AddAsync(response.Text).ConfigureAwait(false))
            {
                return null;
            }
        }

        // The write puts the rest of the text in front of the usage and the tool events.
        if (!await answer.Batcher.AppendAsync([ChatTurnEvents.Usage(run.Totals.ToUsage())]).ConfigureAwait(false))
        {
            return null;
        }

        var lease = run.Claim.Lease;
        var maxToolCalls = options.Value.MaxToolCallsPerTurn;
        var results = new List<ChatTurnToolMessage>();
        var counted = 0;
        foreach (var call in calls)
        {
            run.Cancelled.ThrowIfCancellationRequested();
            var toolMessageId = Guid.NewGuid();
            var started = ChatTurnEvents.ToolStarted(answer.MessageId, toolMessageId, call.Name, executor.Describe(call));
            if (!await writer.AppendAsync(lease, [started], run.Signals.LeaseLost).ConfigureAwait(false))
            {
                return null;
            }

            var toolName = executor.KnownName(call);
            using var span = ChatTelemetry.StartToolCall(toolName);
            var startedAt = this.Clock.GetTimestamp();
            ChatToolAnswer toolAnswer;
            if (run.Totals.ToolCalls + counted < maxToolCalls)
            {
                counted++;
                toolAnswer = await executor.RunAsync(call, run.Cancelled).ConfigureAwait(false);
            }
            else
            {
                toolAnswer = ChatToolAnswer.Refused($"The answer to this message can use at most {maxToolCalls} tool calls, and ProPR ran all of them.");
            }

            span?
                .SetTag("chat.tool.outcome", ChatTelemetry.Name(toolAnswer.Outcome))
                .SetTag("chat.tool.result_characters", toolAnswer.Result.Length)
                .Stop();
            telemetry?.ToolCalled(toolName, toolAnswer.Outcome);
            var message = new ChatTurnToolMessage(
                toolMessageId,
                new ChatToolResult(
                    call.CallId,
                    call.Name,
                    toolAnswer.Result,
                    toolAnswer.Summary,
                    toolAnswer.Outcome,
                    (long)this.Clock.GetElapsedTime(startedAt).TotalMilliseconds,
                    toolAnswer.Repositories.Count > 0 ? toolAnswer.Repositories : null,
                    toolAnswer.Comment));
            results.Add(message);
            if (!await writer.AppendAsync(lease, [ChatTurnEvents.ToolCompleted(answer.MessageId, message)], run.Signals.LeaseLost).ConfigureAwait(false))
            {
                return null;
            }
        }

        var step = new ChatTurnStep(
            answer.MessageId,
            StepContent(answer.Text, response, calls),
            run.Claim.Model,
            callUsage,
            results,
            counted,
            Guid.NewGuid());
        if (!await writer.StoreStepAsync(lease, step, run.Signals.LeaseLost).ConfigureAwait(false))
        {
            return null;
        }

        run.Totals = run.Totals with { ToolCalls = run.Totals.ToolCalls + counted };
        run.ToolResults.AddRange(results.Select(result => ((Guid?)run.Claim.TurnId, result.Result)));
        return step;
    }

    private static ChatMessageContent StepContent(string text, ChatResponse response, IReadOnlyList<FunctionCallContent> calls)
    {
        var reasoning = response.Messages
            .SelectMany(message => message.Contents)
            .OfType<TextReasoningContent>()
            .Where(content => content.Text.Length > 0 || !string.IsNullOrEmpty(content.ProtectedData))
            .Select(content => new ChatReasoning(content.Text, content.ProtectedData))
            .ToList();
        return new ChatMessageContent(
            text.Length > 0 ? text : null,
            ToolCalls:
            [
                .. calls.Select(call => new ChatToolCall(
                    call.CallId, call.Name, JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()), ProviderData(call)))
            ],
            Reasoning: reasoning.Count > 0 ? reasoning : null);
    }

    private static Dictionary<string, string>? ProviderData(FunctionCallContent call)
    {
        var data = new Dictionary<string, string>();
        foreach (var (key, value) in call.AdditionalProperties ?? [])
        {
            if (value is string text)
            {
                data[key] = text;
            }
        }

        return data.Count > 0 ? data : null;
    }

    private ChatTurnTextBatcher CreateBatcher(Run run) =>
        new(writer, run.Claim.Lease, run.Answer.MessageId, this.Clock, run.Signals.LeaseLost);

    // The text of the answer, and whether it is cut at the limit of an assistant message.
    private static (string Text, bool Cut) TextOf(ChatTurnAnswer answer, ChatResponse response)
    {
        if (answer.Batcher is { } batcher)
        {
            return (batcher.Text, batcher.LimitReached);
        }

        var text = response.Text ?? string.Empty;
        if (text.Length <= ChatTurnLimits.MaxAssistantCharacters)
        {
            return (text, false);
        }

        // A cut between the two halves of a surrogate pair would leave half a character, so the cut moves before the pair.
        var length = ChatTurnLimits.MaxAssistantCharacters;
        if (char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]))
        {
            length--;
        }

        return (text[..length], true);
    }

    // The provider charged the call, so the record is not cancelled by any signal of the run. A failed attempt changed
    // nothing, so the runner repeats it; after the last attempt, the call is missing from the totals and the budget, and the
    // error is logged. The answer keeps the usage before the first attempt, so a signal that arrives during or after the
    // record does not record the call a second time.
    private async Task<ChatTurnUsage> RecordModelCallAsync(Run run, IResolvedAiChatRuntime runtime, AiTokenUsage tokens)
    {
        var claim = run.Claim;
        var callUsage = Usage(runtime, tokens);
        run.Answer.RecordedUsage = callUsage;
        var totals = run.Totals.With(callUsage);
        var call = new ChatTurnModelCall(
            claim.TurnId,
            Guid.NewGuid(),
            claim.ClientId,
            runtime.Connection.Id,
            runtime.Model.RemoteModelId,
            runtime.LogicalModelName ?? string.Empty,
            tokens.InputTokens,
            tokens.OutputTokens,
            tokens.CachedInputTokens,
            tokens.CacheWriteTokens,
            tokens.ReasoningTokens,
            callUsage.CostUsd,
            callUsage.CostIsApproximate);
        for (var attempt = 1;; attempt++)
        {
            try
            {
                // The totals of the database lack the calls of this run whose record failed, and the limits count them.
                run.Totals = await writer.RecordModelCallAsync(call, CancellationToken.None).ConfigureAwait(false) is { } recorded
                    ? run.Unrecorded.Aggregate(recorded, (sum, missing) => sum.With(missing))
                    : totals;
                return callUsage;
            }
            catch (Exception ex) when (attempt < MaxRecordAttempts)
            {
                LogRecordRetried(logger, claim.TurnId, attempt, ex);
            }
            catch (Exception ex)
            {
                // The limits of the turn still count the call in this run.
                LogRecordFailed(logger, claim.TurnId, attempt, ex);
                run.Totals = totals;
                run.Unrecorded.Add(callUsage);
                return callUsage;
            }
        }
    }

    private async Task<ChatTurnRunOutcome> EndCancelledAsync(Run run)
    {
        var answer = run.Answer;
        var callUsage = answer.RecordedUsage ?? await this.RecordEndedStreamAsync(run).ConfigureAwait(false);
        if (run.Signals.LeaseLost.IsCancellationRequested)
        {
            return ChatTurnRunOutcome.LeaseLost;
        }

        var reason = run.Signals.StopRequested.IsCancellationRequested ? ChatTurnStopReasons.User
            : run.TimeExpired.IsCancellationRequested ? ChatTurnStopReasons.Time
            : null;
        if (reason is null)
        {
            return ChatTurnRunOutcome.Interrupted;
        }

        // A streamed answer keeps the text that arrived before the stop and the usage of the call. A model call without
        // streaming ended without an answer, so no text was produced and no usage is known.
        var stopped = ChatTurnEnd.Stopped(answer.MessageId, answer.Text, run.Claim.Model, reason) with
        {
            CallUsage = callUsage,
            WrittenCharacters = answer.WrittenCharacters,
        };
        return await this.FinishAsync(run, stopped).ConfigureAwait(false);
    }

    // Records a streamed model call that ended before the end of its stream, with the usage that the provider reported so
    // far, or else with the estimate of the request and the streamed text. Returns null when no streamed call started.
    private async Task<ChatTurnUsage?> RecordEndedStreamAsync(Run run)
    {
        if (run.Answer is not { Batcher: { } batcher, Runtime: { } runtime } answer)
        {
            return null;
        }

        // An estimated usage makes the cost approximate wherever ProPR prices it.
        var tokens = batcher.ReportedUsage is { } reported
            ? AiTokenUsageExtractor.FromUsage(reported)
            : this.EstimateTokens(runtime, answer.RequestTokens, batcher.EstimateOutputTokens);
        return await this.RecordModelCallAsync(run, runtime, tokens).ConfigureAwait(false);
    }

    // Records a streamed model call that failed after the provider sent text, a tool call or a usage, because the provider has charged the
    // tokens until then. A call that failed before that is not recorded, as a failed call without streaming.
    private async Task RecordFailedStreamAsync(Run run)
    {
        if (run.Answer is { RecordedUsage: null, Batcher: { } batcher } && batcher.HasOutput)
        {
            await this.RecordEndedStreamAsync(run).ConfigureAwait(false);
        }
    }

    // An estimated usage makes the cost approximate wherever ProPR prices it.
    private AiTokenUsage EstimateTokens(IResolvedAiChatRuntime runtime, long requestTokens, Func<Func<string, int>, long> outputTokens) =>
        new(requestTokens, outputTokens(text => tokenEstimator.EstimateTokens(runtime.Model.TokenizerName, text)), IsEstimated: true);

    private Task<ChatTurnRunOutcome> FailProviderAsync(Run run, ProviderCallFailedException ex)
    {
        LogModelCallFailed(logger, run.Claim.TurnId, ex.Verdict.HttpStatus, ex.Verdict.IsTransient);

        // The user sees a message that ProPR derives from the classification of the failure: whether it is temporary, the HTTP
        // status and the advice of ProPR for that status. The reason of the verdict and the message of the exception can hold
        // text that the provider or a token service wrote, so the runner does not use them.
        var refused = !ex.Verdict.IsTransient;
        var message = refused ? ChatCodes.ModelRefusedMessage : ChatCodes.ModelUnavailableMessage;
        if (ex.Verdict.HttpStatus is { } status)
        {
            message = $"{message} The provider answered with HTTP status {status}. {DriverFailureMapper.ActionHintFor(status)}";
        }

        return this.FailAsync(run, refused ? ChatCodes.ModelRefused : ChatCodes.ModelUnavailable, message);
    }

    private Task<ChatTurnRunOutcome> FailAsync(Run run, string code, string message) =>
        this.FinishAsync(run, ChatTurnEnd.Failed(run.Answer.MessageId, run.Claim.Model, code, message));

    // The end is written under the lease only. A stop of the instance after the answer arrived still stores the answer,
    // so the model call does not run again.
    private async Task<ChatTurnRunOutcome> FinishAsync(Run run, ChatTurnEnd end)
    {
        try
        {
            // A stop that arrived before the write ends the turn as stopped, so the report uses the end that the store wrote.
            run.End = await writer.FinishAsync(run.Claim.Lease, end, run.Signals.LeaseLost).ConfigureAwait(false);
            return run.End is null ? ChatTurnRunOutcome.LeaseLost : ChatTurnRunOutcome.Ended;
        }
        catch (OperationCanceledException) when (run.Signals.LeaseLost.IsCancellationRequested)
        {
            return ChatTurnRunOutcome.LeaseLost;
        }
    }

    // A response without usage did not report what the call cost, so its cost is unknown and not zero, and the monthly
    // scopes of the budget read as a lower bound.
    private static ChatTurnUsage Usage(IResolvedAiChatRuntime runtime, AiTokenUsage usage)
    {
        if (!HasTokens(usage))
        {
            return new ChatTurnUsage(0, 0, 0, 0, null, true);
        }

        var model = runtime.Model;
        var cost = AiCostCalculator.Calculate(
            usage,
            new ModelPricing(model.InputCostPer1MUsd, model.OutputCostPer1MUsd, model.CachedInputCostPer1MUsd, model.CacheWriteCostPer1MUsd));
        return new ChatTurnUsage(
            usage.InputTokens,
            usage.OutputTokens,
            usage.CachedInputTokens,
            usage.ReasoningTokens,
            cost.Usd,
            cost.IsApproximate);
    }

    /// <summary>The state of one run of a turn.</summary>
    /// <param name="claim">The claim of the worker.</param>
    /// <param name="signals">The signals of the worker.</param>
    /// <param name="timeExpired">Signalled when the turn reaches its time limit.</param>
    /// <param name="cancelled">Signalled with any signal of the worker or the time limit.</param>
    private sealed class Run(ChatTurnClaim claim, ChatTurnRunSignals signals, CancellationToken timeExpired, CancellationToken cancelled)
    {
        public ChatTurnClaim Claim { get; } = claim;

        public ChatTurnRunSignals Signals { get; } = signals;

        public CancellationToken TimeExpired { get; } = timeExpired;

        public CancellationToken Cancelled { get; } = cancelled;

        /// <summary>The assistant message of the current model call.</summary>
        public ChatTurnAnswer Answer { get; set; } = new(Guid.NewGuid());

        /// <summary>The monthly caps and the spend of the client and the tenant, or null without a cap.</summary>
        public BudgetScope? Budget { get; set; }

        /// <summary>The codes of the notices that the run wrote.</summary>
        public HashSet<string> Notices { get; } = [];

        /// <summary>The kind of the conversation in the span of the run, or null before the run read the conversation.</summary>
        public string? ConversationKind { get; set; }

        /// <summary>Whether the run started a model call, so data of the conversation went to the AI provider.</summary>
        public bool CalledModel { get; set; }

        /// <summary>The tool results of the conversation with the stored steps of this run, and the turns that wrote them.</summary>
        public List<(Guid? TurnId, ChatToolResult Result)> ToolResults { get; } = [];

        /// <summary>The end that the run wrote, or null while the turn runs.</summary>
        public ChatTurnEnd? End { get; set; }

        /// <summary>The model calls of the run whose record failed, so the stored totals lack them.</summary>
        public List<ChatTurnUsage> Unrecorded { get; } = [];

        /// <summary>The totals of the turn with the earlier runs.</summary>
        public ChatTurnTotals Totals { get; set; } = claim.Totals;
    }

    /// <summary>The assistant message of a model call and the text that the model wrote for it.</summary>
    private sealed class ChatTurnAnswer(Guid messageId)
    {
        public Guid MessageId { get; } = messageId;

        /// <summary>The batcher of the text, or null before the model call and for an answer without streaming and tool calls.</summary>
        public ChatTurnTextBatcher? Batcher { get; set; }

        public string Text => this.Batcher?.Text ?? string.Empty;

        public int WrittenCharacters => this.Batcher?.WrittenCharacters ?? 0;

        /// <summary>
        ///     The runtime of the streamed model call, or null before the call, for a driver without streaming and for a call
        ///     that ended before ProPR sent it.
        /// </summary>
        public IResolvedAiChatRuntime? Runtime { get; set; }

        /// <summary>The estimated input tokens of the streamed model call.</summary>
        public long RequestTokens { get; set; }

        /// <summary>The usage of the model call that the runner recorded, or null while no call is recorded.</summary>
        public ChatTurnUsage? RecordedUsage { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Attempt {Attempt} to record the model call of chat turn {TurnId} failed.")]
    private static partial void LogRecordRetried(ILogger logger, Guid turnId, int attempt, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The model call of chat turn {TurnId} is not recorded after {Attempt} attempts, so its tokens and cost are missing from the budget.")]
    private static partial void LogRecordFailed(ILogger logger, Guid turnId, int attempt, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Chat turn {TurnId} failed.")]
    private static partial void LogTurnFailed(ILogger logger, Guid turnId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The model call of chat turn {TurnId} failed with HTTP status {HttpStatus}; transient: {IsTransient}.")]
    private static partial void LogModelCallFailed(ILogger logger, Guid turnId, int? httpStatus, bool isTransient);
}
