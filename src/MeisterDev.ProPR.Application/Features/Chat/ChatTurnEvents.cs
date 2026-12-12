// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The types of the events of a turn.</summary>
public static class ChatTurnEventTypes
{
    /// <summary>ProPR stored the message of the user and queued the turn.</summary>
    public const string Queued = "turn.queued";

    /// <summary>A worker claimed the turn and started the first model call.</summary>
    public const string Started = "turn.started";

    /// <summary>A worker continued the turn after the instance that ran it stopped.</summary>
    public const string Resumed = "turn.resumed";

    /// <summary>The model produced more text of the assistant message.</summary>
    public const string TextDelta = "text.delta";

    /// <summary>ProPR started a tool call.</summary>
    public const string ToolStarted = "tool.started";

    /// <summary>A tool call ended.</summary>
    public const string ToolCompleted = "tool.completed";

    /// <summary>A model call ended; the numbers are the totals of the turn so far.</summary>
    public const string Usage = "usage";

    /// <summary>ProPR reports a condition to the user.</summary>
    public const string Notice = "notice";

    /// <summary>The turn ended with an answer.</summary>
    public const string Completed = "turn.completed";

    /// <summary>The turn ended without a full answer, and ProPR stored what it had.</summary>
    public const string Stopped = "turn.stopped";

    /// <summary>The turn failed.</summary>
    public const string Failed = "turn.failed";

    /// <summary>Whether the event type ends a turn.</summary>
    /// <param name="type">The type of the event.</param>
    public static bool IsFinal(string type) => type is Completed or Stopped or Failed;
}

/// <summary>A new event of a turn.</summary>
/// <param name="Type">The type of the event, as one of <see cref="ChatTurnEventTypes" />.</param>
/// <param name="Data">The data of the event as JSON.</param>
/// <param name="HasContent">
///     Whether the data holds content of the conversation, such as text or a failure message. ProPR encrypts such data under
///     the purpose of the user and keeps the data of other events, which hold ids, numbers and states, readable.
/// </param>
public sealed record ChatTurnEventWrite(string Type, string Data, bool HasContent);

/// <summary>Builds the events of a turn with their data.</summary>
public static class ChatTurnEvents
{
    private static readonly JsonSerializerOptions DataJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>The event <c>turn.queued</c>.</summary>
    public static ChatTurnEventWrite Queued(Guid turnId, Guid conversationId, Guid userMessageId, Guid modelId, string modelName) =>
        Plain(
            ChatTurnEventTypes.Queued,
            new { turnId, conversationId, userMessageId, model = new { id = modelId, name = modelName } });

    /// <summary>The event <c>turn.started</c>.</summary>
    public static ChatTurnEventWrite Started(DateTimeOffset startedAt) => Plain(ChatTurnEventTypes.Started, new { startedAt });

    /// <summary>The event <c>turn.resumed</c>.</summary>
    /// <param name="discardedMessageId">The assistant message of the interrupted model call, whose partial text the panel removes, or null.</param>
    /// <param name="resumeCount">How often the turn lost its instance.</param>
    public static ChatTurnEventWrite Resumed(Guid? discardedMessageId, int resumeCount) =>
        Plain(ChatTurnEventTypes.Resumed, new { discardedMessageId, resumeCount });

    /// <summary>The event <c>text.delta</c>. The text is content, so ProPR encrypts the data.</summary>
    public static ChatTurnEventWrite TextDelta(Guid messageId, string text) =>
        WithContent(ChatTurnEventTypes.TextDelta, new { messageId, text });

    /// <summary>
    ///     The event <c>tool.started</c>. The summary can hold a repository path or a search text, so ProPR encrypts the data.
    /// </summary>
    /// <param name="messageId">The assistant message that asked for the call.</param>
    /// <param name="callId">The tool message that stores the result when the step is complete.</param>
    /// <param name="tool">The name of the tool.</param>
    /// <param name="summary">What the call does.</param>
    public static ChatTurnEventWrite ToolStarted(Guid messageId, Guid callId, string tool, string summary) =>
        WithContent(ChatTurnEventTypes.ToolStarted, new { messageId, callId, tool, summary });

    /// <summary>The event <c>tool.completed</c> with the outcome and without the result.</summary>
    /// <param name="messageId">The assistant message that asked for the call.</param>
    /// <param name="call">The tool message with the result.</param>
    public static ChatTurnEventWrite ToolCompleted(Guid messageId, ChatTurnToolMessage call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var result = call.Result;
        return WithContent(
            ChatTurnEventTypes.ToolCompleted,
            new
            {
                messageId,
                callId = call.MessageId,
                tool = result.ToolName,
                outcome = result.Outcome.ToString().ToLowerInvariant(),
                summary = result.Summary,
                durationMs = result.DurationMs,
                characters = result.Result.Length,
            });
    }

    /// <summary>The event <c>usage</c> with the totals of the turn so far.</summary>
    public static ChatTurnEventWrite Usage(ChatTurnUsage usage) => Plain(ChatTurnEventTypes.Usage, UsageData(usage));

    /// <summary>The event <c>notice</c>. The message can name content, so ProPR encrypts the data.</summary>
    public static ChatTurnEventWrite Notice(string code, string message) => WithContent(ChatTurnEventTypes.Notice, new { code, message });

    /// <summary>The event <c>turn.completed</c>.</summary>
    public static ChatTurnEventWrite Completed(Guid messageId, string? limit, ChatTurnUsage? usage) =>
        Plain(ChatTurnEventTypes.Completed, new { messageId, limit, usage = usage is null ? null : UsageData(usage) });

    /// <summary>The event <c>turn.stopped</c>.</summary>
    public static ChatTurnEventWrite Stopped(Guid messageId, string reason) => Plain(ChatTurnEventTypes.Stopped, new { messageId, reason });

    /// <summary>The event <c>turn.failed</c>. A failure message is content, so ProPR encrypts the data.</summary>
    public static ChatTurnEventWrite Failed(string code, string message) => WithContent(ChatTurnEventTypes.Failed, new { code, message });

    /// <summary>
    ///     The events that end a turn: the text that the worker has not written yet, the usage and the final event. The text
    ///     goes into events of at most <see cref="ChatTurnTextBatcher.MaxEventCharacters" /> characters.
    /// </summary>
    /// <param name="end">How the turn ends.</param>
    /// <param name="totals">The totals of the stored turn, with every model call that answered.</param>
    public static IReadOnlyList<ChatTurnEventWrite> ForEnd(ChatTurnEnd end, ChatTurnTotals totals)
    {
        ArgumentNullException.ThrowIfNull(end);
        ArgumentNullException.ThrowIfNull(totals);
        var events = new List<ChatTurnEventWrite>();
        var written = Math.Clamp(end.WrittenCharacters, 0, end.Text.Length);
        while (written < end.Text.Length)
        {
            var length = Math.Min(ChatTurnTextBatcher.MaxEventCharacters, end.Text.Length - written);
            if (written + length < end.Text.Length && char.IsHighSurrogate(end.Text[written + length - 1]))
            {
                length--;
            }

            events.Add(TextDelta(end.MessageId, end.Text.Substring(written, length)));
            written += length;
        }

        // The usage holds the totals of the turn. Without a model call that answered, there is no usage. The cost is
        // approximate when the call of the message or an earlier call of the turn had no price or no measured usage.
        var usage = end.CallUsage is not null || totals.ModelCalls > 0
            ? totals.ToUsage() with { CostIsApproximate = totals.CostIsApproximate || end.CallUsage?.CostIsApproximate == true }
            : null;
        if (usage is not null)
        {
            events.Add(Usage(usage));
        }

        events.Add(
            end.Status switch
            {
                ChatTurnStatus.Completed => Completed(end.MessageId, end.Limit, usage),
                ChatTurnStatus.Stopped => Stopped(end.MessageId, end.StopReason ?? ChatTurnStopReasons.User),
                _ => Failed(end.ErrorCode ?? ChatCodes.InternalError, end.ErrorMessage ?? ChatCodes.InternalErrorMessage),
            });
        return events;
    }

    /// <summary>
    ///     Builds the final event of an ended turn from the row of the turn, for a reader that asks after the purge deleted
    ///     the events. The event carries the sequence of the deleted final event. The event <c>turn.completed</c> carries no
    ///     usage, and the event <c>turn.failed</c> carries the message of its code.
    /// </summary>
    /// <param name="turn">The ended turn.</param>
    public static ChatTurnEvent FinalFromTurn(ChatTurnSnapshot turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var messageId = turn.AnswerMessageId ?? Guid.Empty;
        var final = turn.Status switch
        {
            ChatTurnStatus.Completed => Completed(messageId, turn.Limit, null),
            ChatTurnStatus.Stopped => Stopped(messageId, turn.StopReason ?? ChatTurnStopReasons.User),
            ChatTurnStatus.Failed => Failed(turn.ErrorCode ?? ChatCodes.InternalError, ChatCodes.FailureMessage(turn.ErrorCode ?? ChatCodes.InternalError)),
            _ => throw new ArgumentException("Only an ended turn has a final event.", nameof(turn)),
        };
        return new ChatTurnEvent(turn.LastEventSequence, final.Type, final.Data, turn.EndedAt ?? default);
    }

    private static object UsageData(ChatTurnUsage usage) => new
    {
        inputTokens = usage.InputTokens,
        outputTokens = usage.OutputTokens,
        cachedInputTokens = usage.CachedInputTokens,
        reasoningTokens = usage.ReasoningTokens,
        costUsd = usage.CostUsd,
        costIsApproximate = usage.CostIsApproximate,
    };

    private static ChatTurnEventWrite Plain(string type, object data) => new(type, JsonSerializer.Serialize(data, DataJson), false);

    private static ChatTurnEventWrite WithContent(string type, object data) => new(type, JsonSerializer.Serialize(data, DataJson), true);
}

/// <summary>Why a turn stopped.</summary>
public static class ChatTurnStopReasons
{
    /// <summary>The user stopped the turn.</summary>
    public const string User = "user";

    /// <summary>The turn ran for the longest time that the installation allows.</summary>
    public const string Time = "time";
}

/// <summary>The limits that end the tool calls or the answer of a turn.</summary>
public static class ChatTurnLimits
{
    /// <summary>The model wrote more text than an assistant message holds.</summary>
    public const string Output = "output";

    /// <summary>The turn ran the most tool calls that the installation allows.</summary>
    public const string ToolCalls = "tool_calls";

    /// <summary>The turn made the most model calls that the installation allows.</summary>
    public const string ModelCalls = "model_calls";

    /// <summary>The input tokens of the model calls of the turn reached the sum that the installation allows.</summary>
    public const string InputTokens = "input_tokens";

    /// <summary>The most characters of text that ProPR stores in one assistant message.</summary>
    public const int MaxAssistantCharacters = 32_000;
}
