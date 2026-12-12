// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The state of a turn: one message of the user and the work that answers it.</summary>
public enum ChatTurnStatus
{
    /// <summary>ProPR stored the message of the user, and the turn waits for a worker.</summary>
    Queued = 0,

    /// <summary>A worker holds the lease of the turn and answers the message.</summary>
    Running = 1,

    /// <summary>The turn ended with an answer.</summary>
    Completed = 2,

    /// <summary>The user stopped the turn, and ProPR stored the text produced until then.</summary>
    Stopped = 3,

    /// <summary>The turn ended without an answer.</summary>
    Failed = 4,
}

/// <summary>The queued or running turn of a conversation.</summary>
/// <param name="Id">The turn.</param>
/// <param name="Status">Queued or running.</param>
/// <param name="CreatedAt">When ProPR stored the message of the user and queued the turn.</param>
/// <param name="StartedAt">When a worker first claimed the turn, or null while no worker has claimed it.</param>
/// <param name="LastEventSequence">The sequence of the newest event of the turn.</param>
public sealed record ChatActiveTurn(
    Guid Id,
    ChatTurnStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    int LastEventSequence);

/// <summary>The lease of a worker on a running turn.</summary>
/// <remarks>
///     The generation changes with every claim, so a worker that paused past the expiry of its lease and lost the turn to
///     another worker holds an old generation, and every write with it is refused.
/// </remarks>
/// <param name="TurnId">The turn.</param>
/// <param name="ConversationId">The conversation of the turn.</param>
/// <param name="Owner">The worker that holds the lease, as <c>{MachineName}:{ProcessId}</c>.</param>
/// <param name="Generation">The generation of the claim.</param>
/// <param name="ExpiresAt">When the lease expires unless the worker renews it.</param>
public sealed record ChatTurnLease(Guid TurnId, Guid ConversationId, string Owner, long Generation, DateTimeOffset ExpiresAt);

/// <summary>The totals of the model calls and tool calls of a turn.</summary>
/// <param name="ModelCalls">The model calls that answered.</param>
/// <param name="ToolCalls">The tool calls.</param>
/// <param name="InputTokens">The input tokens of the model calls.</param>
/// <param name="OutputTokens">The output tokens of the model calls.</param>
/// <param name="EstimatedCostUsd">The estimated cost in US dollars, or null when no call had a price.</param>
/// <param name="CostIsApproximate">
///     Whether a recorded call had no price, no usage or an estimated usage, so the cost of the turn is approximate.
/// </param>
/// <param name="CachedInputTokens">The part of the input tokens that the provider served from its prompt cache.</param>
/// <param name="ReasoningTokens">The part of the output tokens that the model spent on reasoning.</param>
public sealed record ChatTurnTotals(
    int ModelCalls,
    int ToolCalls,
    long InputTokens,
    long OutputTokens,
    decimal? EstimatedCostUsd,
    bool CostIsApproximate = false,
    long CachedInputTokens = 0,
    long ReasoningTokens = 0)
{
    /// <summary>The totals of a turn without a model call.</summary>
    public static ChatTurnTotals None { get; } = new(0, 0, 0, 0, null);

    /// <summary>Returns the totals with one more model call.</summary>
    /// <param name="call">The tokens and the cost of the call.</param>
    public ChatTurnTotals With(ChatTurnUsage call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return this with
        {
            ModelCalls = this.ModelCalls + 1,
            InputTokens = this.InputTokens + call.InputTokens,
            OutputTokens = this.OutputTokens + call.OutputTokens,
            CachedInputTokens = this.CachedInputTokens + call.CachedInputTokens,
            ReasoningTokens = this.ReasoningTokens + call.ReasoningTokens,
            EstimatedCostUsd = call.CostUsd is { } cost ? (this.EstimatedCostUsd ?? 0m) + cost : this.EstimatedCostUsd,
            CostIsApproximate = this.CostIsApproximate || call.CostIsApproximate || call.CostUsd is null,
        };
    }

    /// <summary>The totals as the event <c>usage</c> reports them.</summary>
    public ChatTurnUsage ToUsage() =>
        new(this.InputTokens, this.OutputTokens, this.CachedInputTokens, this.ReasoningTokens, this.EstimatedCostUsd, this.CostIsApproximate);
}

/// <summary>A model call of a turn that answered, with the tokens and the cost that the provider charges for it.</summary>
/// <remarks>
///     ProPR records the call in the totals of the turn and in the daily usage sample of the client in one transaction, so
///     the monthly hard caps of the client and the tenant count the call once.
/// </remarks>
/// <param name="TurnId">The turn.</param>
/// <param name="CallId">The call. A second record with the same id changes nothing.</param>
/// <param name="ClientId">The client that pays.</param>
/// <param name="ConnectionId">The AI connection that answered.</param>
/// <param name="RemoteModelId">The model of the provider that answered, as the usage samples name it.</param>
/// <param name="LogicalModelName">The logical model of the runtime, or an empty text.</param>
/// <param name="InputTokens">The input tokens.</param>
/// <param name="OutputTokens">The output tokens.</param>
/// <param name="CachedInputTokens">The part of the input tokens that the provider served from its prompt cache.</param>
/// <param name="CacheWriteTokens">The input tokens that the provider wrote to its prompt cache.</param>
/// <param name="ReasoningTokens">The part of the output tokens that the model spent on reasoning.</param>
/// <param name="CostUsd">The estimated cost in US dollars, or null when the model has no price or the response reported no usage.</param>
/// <param name="CostIsApproximate">
///     Whether the cost of the call is approximate: the provider reported no usage, the model has no rate for a part of the
///     tokens, or the tokens are an estimate. A streamed answer that ended before the provider reported its usage carries
///     the estimate of its request and its streamed text. The turn and the daily usage sample keep the flag.
/// </param>
public sealed record ChatTurnModelCall(
    Guid TurnId,
    Guid CallId,
    Guid ClientId,
    Guid ConnectionId,
    string RemoteModelId,
    string LogicalModelName,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CacheWriteTokens,
    long ReasoningTokens,
    decimal? CostUsd,
    bool CostIsApproximate = false);

/// <summary>A turn that a worker claimed, with the lease and the facts that the run of the turn needs.</summary>
/// <param name="Lease">The lease of the worker.</param>
/// <param name="TenantId">The tenant of the client.</param>
/// <param name="ClientId">The client.</param>
/// <param name="UserId">The user who owns the conversation.</param>
/// <param name="UserMessageId">The message of the user that the turn answers.</param>
/// <param name="Model">The chat model that the user selected for the turn.</param>
/// <param name="ReasoningLevel">The reasoning level of the chat model when the turn was queued, or null.</param>
/// <param name="ResumeCount">How often a worker lost the turn because its instance stopped.</param>
/// <param name="CurrentMessageId">
///     The assistant message of the model call that an earlier run of the turn started and did not finish, or null when no
///     earlier run reached the model call.
/// </param>
/// <param name="StopRequested">Whether the user asked to stop the turn before this claim.</param>
/// <param name="CreatedAt">When the turn was queued.</param>
/// <param name="StartedAt">When a worker first started the turn; the time limit of a turn counts from it.</param>
/// <param name="Totals">The totals of the turn before this claim.</param>
/// <param name="TraceParent">The W3C trace context of the request that queued the turn, or null.</param>
/// <param name="Definitions">The versions of the instructions, skills and the agent that the turn uses, or null for a turn without them.</param>
public sealed record ChatTurnClaim(
    ChatTurnLease Lease,
    Guid TenantId,
    Guid ClientId,
    Guid UserId,
    Guid UserMessageId,
    ChatModelReference Model,
    string? ReasoningLevel,
    int ResumeCount,
    Guid? CurrentMessageId,
    bool StopRequested,
    DateTimeOffset CreatedAt,
    DateTimeOffset StartedAt,
    ChatTurnTotals Totals,
    string? TraceParent = null,
    ChatTurnDefinitions? Definitions = null)
{
    /// <summary>The turn.</summary>
    public Guid TurnId => this.Lease.TurnId;

    /// <summary>The conversation of the turn.</summary>
    public Guid ConversationId => this.Lease.ConversationId;

    /// <summary>Whether an earlier run of the turn started a model call, so this run continues the turn.</summary>
    public bool IsContinuation => this.CurrentMessageId is not null;
}

/// <summary>The result of a renewal of a lease.</summary>
/// <param name="Renewed">Whether the worker still holds the lease. False when another worker holds it or the turn ended or is deleted.</param>
/// <param name="StopRequested">Whether the user asked to stop the turn.</param>
public sealed record ChatTurnRenewal(bool Renewed, bool StopRequested)
{
    /// <summary>The worker lost the lease, or the turn is deleted.</summary>
    public static ChatTurnRenewal Lost { get; } = new(false, false);

    /// <summary>The lease is renewed, and the user did not ask to stop the turn.</summary>
    public static ChatTurnRenewal Kept { get; } = new(true, false);

    /// <summary>The lease is renewed, and the user asked to stop the turn.</summary>
    public static ChatTurnRenewal StopFlagged { get; } = new(true, true);
}

/// <summary>A running turn whose lease expired, as the sweep found it.</summary>
/// <param name="TurnId">The turn.</param>
/// <param name="ConversationId">The conversation of the turn.</param>
/// <param name="Generation">The generation of the expired lease.</param>
public sealed record ChatTurnExpiredLease(Guid TurnId, Guid ConversationId, long Generation);

/// <summary>What the sweep did with a turn whose lease expired.</summary>
public enum ChatTurnRequeueOutcome
{
    /// <summary>The lease was renewed, the turn ended or another sweep took it back first, so the sweep changed nothing.</summary>
    Unchanged = 0,

    /// <summary>The sweep moved the turn back to queued, so another worker continues it.</summary>
    Requeued = 1,

    /// <summary>The turn lost its instance the last allowed time, and the sweep failed it with <c>instance_lost</c>.</summary>
    Failed = 2,

    /// <summary>The turn lost its instance the last allowed time after the user stopped it, and the sweep ended it as stopped.</summary>
    Stopped = 3,
}

/// <summary>A new turn: the message of the user and the model that answers it.</summary>
/// <param name="TurnId">The identifier of the turn, which a registered execution authority knows from the admission.</param>
/// <param name="TenantId">The tenant of the client.</param>
/// <param name="ClientId">The client.</param>
/// <param name="UserId">The user who owns the conversation.</param>
/// <param name="ConversationId">The conversation.</param>
/// <param name="Text">The text of the message.</param>
/// <param name="ViewContext">The view in which the user wrote the message, or null.</param>
/// <param name="Model">The chat model.</param>
/// <param name="ModelName">The name of the chat model, for the event <c>turn.queued</c>.</param>
/// <param name="ReasoningLevel">The reasoning level of the chat model, or null for the default level of the model.</param>
/// <param name="TraceParent">The W3C trace context of the request that sends the message, or null.</param>
/// <param name="Selection">The versions of the instructions, skills and the agent that the turn uses, or null for a turn without them.</param>
public sealed record ChatTurnCreate(
    Guid TurnId,
    Guid TenantId,
    Guid ClientId,
    Guid UserId,
    Guid ConversationId,
    string Text,
    ChatViewContext? ViewContext,
    ChatModelReference Model,
    string ModelName,
    string? ReasoningLevel,
    string? TraceParent,
    ChatDefinitionSelection? Selection = null);

/// <summary>A message that the user sends.</summary>
/// <param name="Text">The text, from 1 to 16,000 characters.</param>
/// <param name="ModelId">The configured model that answers, or null for the default chat model of the client.</param>
/// <param name="ViewContext">The view in which the user wrote the message, or null.</param>
/// <param name="AgentId">The agent that answers, or null for the built-in agent "General".</param>
/// <param name="SkillId">The skill that the answer follows, or null.</param>
public sealed record ChatMessageDraft(
    string? Text,
    Guid? ModelId = null,
    ChatViewContext? ViewContext = null,
    Guid? AgentId = null,
    Guid? SkillId = null);

/// <summary>The outcome of the creation of a turn.</summary>
public enum ChatTurnCreateOutcome
{
    /// <summary>ProPR stored the message and queued the turn.</summary>
    Created = 0,

    /// <summary>The conversation does not exist or belongs to another user.</summary>
    ConversationNotFound = 1,

    /// <summary>The conversation holds the maximum number of messages or of text.</summary>
    ConversationFull = 2,

    /// <summary>A turn of the conversation is queued or running.</summary>
    TurnRunning = 3,
}

/// <summary>The result of the creation of a turn.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="TurnId">The new turn, when ProPR queued it.</param>
/// <param name="UserMessageId">The stored message of the user, when ProPR queued the turn.</param>
public sealed record ChatTurnCreateResult(ChatTurnCreateOutcome Outcome, Guid? TurnId = null, Guid? UserMessageId = null);

/// <summary>The outcome of a request to stop the active turn of a conversation.</summary>
public enum ChatTurnStopOutcome
{
    /// <summary>The conversation does not exist or belongs to another user.</summary>
    ConversationNotFound = 0,

    /// <summary>The conversation has no queued or running turn.</summary>
    NoActiveTurn = 1,

    /// <summary>The turn was queued, and ProPR ended it as stopped without a model call.</summary>
    Stopped = 2,

    /// <summary>The turn runs, and ProPR set its stop flag, which the worker that runs it reads.</summary>
    StopRequested = 3,
}

/// <summary>The result of a request to stop the active turn of a conversation.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="TurnId">The active turn, or null.</param>
/// <param name="Ended">The record of the turn for the audit log when the stop ended it, or null.</param>
public sealed record ChatTurnStopResult(ChatTurnStopOutcome Outcome, Guid? TurnId = null, ChatTurnAudit? Ended = null);

/// <summary>The answer to a message that ProPR queued as a turn.</summary>
/// <param name="TurnId">The new turn.</param>
/// <param name="UserMessageId">The stored message of the user.</param>
/// <param name="EventsUrl">
///     The path of the event stream of the turn, which the client appends to the base URL of the API, such as
///     <c>/clients/{clientId}/chat/conversations/{conversationId}/turns/{turnId}/events</c>.
/// </param>
public sealed record ChatTurnAccepted(Guid TurnId, Guid UserMessageId, string EventsUrl)
{
    /// <summary>Returns the path of the event stream of a turn, relative to the base URL of the API.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="turnId">The turn.</param>
    public static string EventsPath(Guid clientId, Guid conversationId, Guid turnId) =>
        $"/clients/{clientId:D}/chat/conversations/{conversationId:D}/turns/{turnId:D}/events";
}

/// <summary>The answer to a request to stop the active turn of a conversation.</summary>
/// <param name="TurnId">The turn that ProPR stopped or flagged to stop.</param>
public sealed record ChatTurnStopAccepted(Guid TurnId);

/// <summary>A stored event of a turn with its data.</summary>
/// <param name="Sequence">The position of the event in the turn, from 1.</param>
/// <param name="Type">The type of the event, as one of <see cref="ChatTurnEventTypes" />.</param>
/// <param name="Data">The data of the event as JSON. ProPR decrypts the data of an event with content.</param>
/// <param name="CreatedAt">When ProPR stored the event.</param>
public sealed record ChatTurnEvent(int Sequence, string Type, string Data, DateTimeOffset CreatedAt);

/// <summary>The token counts and the cost of the model calls of a turn so far.</summary>
/// <param name="InputTokens">The input tokens.</param>
/// <param name="OutputTokens">The output tokens.</param>
/// <param name="CachedInputTokens">The part of the input tokens that the provider served from its prompt cache.</param>
/// <param name="ReasoningTokens">The part of the output tokens that the model spent on reasoning.</param>
/// <param name="CostUsd">The estimated cost in US dollars, or null when no call had a price.</param>
/// <param name="CostIsApproximate">
///     Whether a call had no price, no usage, estimated tokens or a rate that stands in for a missing one, so the cost is
///     approximate.
/// </param>
public sealed record ChatTurnUsage(
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long ReasoningTokens,
    decimal? CostUsd,
    bool CostIsApproximate);

/// <summary>A tool call of a completed step with its result.</summary>
/// <param name="MessageId">The tool message that stores the result. The events of the call carry the same identifier.</param>
/// <param name="Result">The result.</param>
public sealed record ChatTurnToolMessage(Guid MessageId, ChatToolResult Result);

/// <summary>A completed step of a turn: an answer of the model with tool calls, and the results of all of its calls.</summary>
/// <remarks>
///     ProPR stores a step as a whole after its last tool call. A worker that continues the turn therefore starts after the
///     last stored step and repeats an interrupted step from its model call on.
/// </remarks>
/// <param name="MessageId">The assistant message of the step.</param>
/// <param name="Content">The text, the tool calls and the reasoning of the assistant message.</param>
/// <param name="Model">The model of the turn.</param>
/// <param name="CallUsage">The token counts and the cost of the model call of the step.</param>
/// <param name="Tools">The results of the tool calls in their order.</param>
/// <param name="ToolCalls">How many of the calls count against the limit of the turn. A call that the limit refused does not count.</param>
/// <param name="NextMessageId">The assistant message that the next model call writes.</param>
public sealed record ChatTurnStep(
    Guid MessageId,
    ChatMessageContent Content,
    ChatModelReference Model,
    ChatTurnUsage CallUsage,
    IReadOnlyList<ChatTurnToolMessage> Tools,
    int ToolCalls,
    Guid NextMessageId);

/// <summary>How a turn ends, as the worker writes it.</summary>
/// <remarks>
///     The totals of the turn are not part of the end: every model call adds its tokens and cost to the turn when it
///     answers, and the end of the turn reads the totals from the stored turn.
/// </remarks>
/// <param name="Status">Completed, stopped or failed.</param>
/// <param name="MessageId">The assistant message that ProPR stores for the end of the turn.</param>
/// <param name="Text">The text of the answer, or the text produced until a stop. Empty for a failure.</param>
/// <param name="Model">The model of the turn.</param>
/// <param name="CallUsage">The token counts and the cost of the model call of the message, or null when no model call answered.</param>
/// <param name="Limit">The limit that ended the answer or the tool calls, as one of <see cref="ChatTurnLimits" />, or null.</param>
/// <param name="StopReason">Why the turn stopped, as one of <see cref="ChatTurnStopReasons" />, or null.</param>
/// <param name="ErrorCode">The code of the failure, or null.</param>
/// <param name="ErrorMessage">The message of the failure for the user, or null.</param>
public sealed record ChatTurnEnd(
    ChatTurnStatus Status,
    Guid MessageId,
    string Text,
    ChatModelReference Model,
    ChatTurnUsage? CallUsage = null,
    string? Limit = null,
    string? StopReason = null,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    /// <summary>A turn that ended with an answer.</summary>
    public static ChatTurnEnd Completed(Guid messageId, string text, ChatModelReference model, ChatTurnUsage? callUsage, string? limit) =>
        new(ChatTurnStatus.Completed, messageId, text, model, callUsage, limit);

    /// <summary>A turn that the user or a limit stopped, with the text produced until then.</summary>
    public static ChatTurnEnd Stopped(Guid messageId, string text, ChatModelReference model, string reason) =>
        new(ChatTurnStatus.Stopped, messageId, text, model, StopReason: reason);

    /// <summary>A turn that failed.</summary>
    public static ChatTurnEnd Failed(Guid messageId, ChatModelReference model, string code, string message) =>
        new(ChatTurnStatus.Failed, messageId, string.Empty, model, ErrorCode: code, ErrorMessage: message);

    /// <summary>
    ///     The number of characters at the start of <see cref="Text" /> that the worker already wrote as <c>text.delta</c>
    ///     events while the model streamed. The end writes the rest of the text before the final event. Zero for an answer
    ///     without streaming, whose whole text the end writes.
    /// </summary>
    public int WrittenCharacters { get; init; }

    /// <summary>
    ///     The end after a stop of the user that ProPR accepted before the end was written. A completed answer keeps its
    ///     text, its usage and its limit, and a failure loses its code, because a stopped turn has no failure code.
    /// </summary>
    public ChatTurnEnd AsStopped() =>
        this.Status == ChatTurnStatus.Stopped
            ? this
            : this with { Status = ChatTurnStatus.Stopped, StopReason = ChatTurnStopReasons.User, ErrorCode = null, ErrorMessage = null };
}
