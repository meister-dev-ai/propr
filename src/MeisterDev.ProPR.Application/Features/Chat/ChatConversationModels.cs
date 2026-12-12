// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The kind of a conversation.</summary>
public enum ChatConversationKind
{
    /// <summary>A conversation about the pull requests and repositories of the client.</summary>
    General = 0,

    /// <summary>A conversation bound to one pull request.</summary>
    PullRequest = 1,
}

/// <summary>Who wrote a message of a conversation.</summary>
public enum ChatMessageRole
{
    /// <summary>The user wrote the message.</summary>
    User = 0,

    /// <summary>The model wrote the message, with its text and its tool calls.</summary>
    Assistant = 1,

    /// <summary>The message holds the result of one tool call.</summary>
    Tool = 2,
}

/// <summary>How a message of a conversation ended.</summary>
public enum ChatMessageStatus
{
    /// <summary>The message is complete.</summary>
    Completed = 0,

    /// <summary>The user stopped the turn while the model wrote the message.</summary>
    Stopped = 1,

    /// <summary>The turn failed while the model wrote the message.</summary>
    Failed = 2,
}

/// <summary>The pull request of a PR chat, as the pull request list of the client stores it.</summary>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record ChatPullRequest(ScmProvider Provider, string HostBaseUrl, string RepositoryId, int Number);

/// <summary>A pull request in a request: the PR of a new PR chat, or the PR by which the list of conversations is filtered.</summary>
/// <param name="Provider">The provider family.</param>
/// <param name="Host">The base address of the host, as the pull request list returns it in <c>hostBaseUrl</c>.</param>
/// <param name="Repository">The provider identifier of the repository, as the pull request list returns it in <c>repositoryId</c>.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record ChatPullRequestReference(ScmProvider? Provider, string? Host, string? Repository, int? Number)
{
    /// <summary>Whether the reference names none of the four parts.</summary>
    public bool IsEmpty => this.Provider is null && string.IsNullOrWhiteSpace(this.Host) && string.IsNullOrWhiteSpace(this.Repository) && this.Number is null;

    /// <summary>
    ///     The identity, or null when a part is missing, the number is not positive, the host is not an absolute address, or
    ///     the host carries user information, a query or a fragment.
    /// </summary>
    public PullRequestIdentity? ToIdentity() =>
        this.Provider is { } provider &&
        !string.IsNullOrWhiteSpace(this.Host) &&
        Uri.TryCreate(this.Host.Trim(), UriKind.Absolute, out var host) &&
        host.UserInfo.Length == 0 &&
        host.Query.Length == 0 &&
        host.Fragment.Length == 0 &&
        !string.IsNullOrWhiteSpace(this.Repository) &&
        this.Number is > 0 and var number
            ? new PullRequestIdentity(provider, this.Host.Trim(), this.Repository.Trim(), number)
            : null;
}

/// <summary>A configured model of an AI connection that answered in a conversation.</summary>
/// <param name="ConnectionId">The AI connection.</param>
/// <param name="ConfiguredModelId">The configured model.</param>
public sealed record ChatModelReference(Guid ConnectionId, Guid ConfiguredModelId);

/// <summary>A conversation of a user in a client, without its messages.</summary>
/// <param name="Id">The conversation.</param>
/// <param name="Kind">A general chat or a PR chat.</param>
/// <param name="PullRequest">The pull request of a PR chat, or null for a general chat.</param>
/// <param name="Title">
///     The first 60 characters of the first message, or the title that the user gave the conversation. Null until the
///     conversation has a message or a title.
/// </param>
/// <param name="CreatedAt">When the user created the conversation.</param>
/// <param name="LastMessageAt">When ProPR stored the last message, or the creation time while the conversation has no message.</param>
/// <param name="MessageCount">The number of stored messages.</param>
/// <param name="InputTokens">The input tokens of every model call of the conversation.</param>
/// <param name="OutputTokens">The output tokens of every model call of the conversation.</param>
/// <param name="EstimatedCostUsd">The estimated cost of the model calls in US dollars, or null when no call had a price.</param>
/// <param name="LastModel">The model of the last answer, or null before the first answer.</param>
/// <param name="RunningTurn">The queued or running turn of the conversation, or null.</param>
/// <param name="LastAgentId">The agent of the last message of the user, or null for "General". The agent can be deleted since.</param>
/// <param name="AcceptsTurn">Whether the messages and the text of the conversation are within the limits that a new turn needs.</param>
public sealed record ChatConversationSummary(
    Guid Id,
    ChatConversationKind Kind,
    ChatPullRequest? PullRequest,
    string? Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastMessageAt,
    int MessageCount,
    long InputTokens,
    long OutputTokens,
    decimal? EstimatedCostUsd,
    ChatModelReference? LastModel,
    ChatActiveTurn? RunningTurn = null,
    Guid? LastAgentId = null,
    [property: JsonIgnore] bool AcceptsTurn = true);

/// <summary>The context of the view in which the user wrote a message, such as a file and a line range of a PR chat.</summary>
/// <param name="Tab">The tab of the PR view, such as <c>changes</c>.</param>
/// <param name="Path">The path of the file that the user looked at.</param>
/// <param name="StartLine">The first line of the range that the user selected.</param>
/// <param name="EndLine">The last line of the range that the user selected.</param>
public sealed record ChatViewContext(string? Tab, string? Path, int? StartLine, int? EndLine);

/// <summary>A tool call of the model.</summary>
/// <param name="Id">The identifier of the call, which the result of the call repeats.</param>
/// <param name="Name">The name of the tool.</param>
/// <param name="Arguments">The arguments of the call as JSON.</param>
/// <param name="ProviderData">
///     Values that the provider attached to the call and expects back with it while the turn runs, such as a signature, or
///     null. Only the next model calls of the same turn read them.
/// </param>
public sealed record ChatToolCall(string Id, string Name, string Arguments, IReadOnlyDictionary<string, string>? ProviderData = null);

/// <summary>
///     A block of reasoning that the provider returned before tool calls and expects back with the results of the calls.
///     Only the next model calls of the same turn read it, and ProPR shows it to nobody.
/// </summary>
/// <param name="Text">The readable part of the block, or an empty text.</param>
/// <param name="ProtectedData">The part that the provider signed or encrypted, or null.</param>
public sealed record ChatReasoning(string Text, string? ProtectedData);

/// <summary>How a tool call ended.</summary>
public enum ChatToolOutcome
{
    /// <summary>The tool read the data.</summary>
    Ok = 0,

    /// <summary>The chat scope or a limit of the turn did not allow the call.</summary>
    Refused = 1,

    /// <summary>The call failed, for example because of invalid arguments.</summary>
    Failed = 2,
}

/// <summary>The result of a tool call.</summary>
/// <param name="CallId">The identifier of the call.</param>
/// <param name="ToolName">The name of the tool.</param>
/// <param name="Result">The result as the model received it, within the bound of a tool result.</param>
/// <param name="Summary">A short description of the step for the display, such as the path of a file that the tool read.</param>
/// <param name="Outcome">How the call ended.</param>
/// <param name="DurationMs">How long the call took, in milliseconds.</param>
/// <param name="Repositories">The host and the provider identifier of each repository whose data the result holds, such as <c>git.example.com/17</c>, or null for none.</param>
/// <param name="Comment">The comment that the call prepared, or null.</param>
public sealed record ChatToolResult(
    string CallId,
    string ToolName,
    string Result,
    string Summary,
    ChatToolOutcome Outcome = ChatToolOutcome.Ok,
    long DurationMs = 0,
    IReadOnlyList<string>? Repositories = null,
    ChatPreparedComment? Comment = null);

/// <summary>A comment that the chat prepared. ProPR stores it encrypted with the tool result, and only the user posts it.</summary>
/// <param name="PullRequest">The pull request of the comment.</param>
/// <param name="RepositoryPath">The path of the repository, for the display.</param>
/// <param name="Content">What the comment writes and where.</param>
/// <param name="ThreadText">For a reply or a status, the author and the beginning of the thread at the time of the call, for the display.</param>
public sealed record ChatPreparedComment(
    ChatPullRequest PullRequest,
    string RepositoryPath,
    PullRequestReviewDraftContent Content,
    string? ThreadText = null);

/// <summary>What became of a comment that the chat prepared.</summary>
/// <param name="State">The state of the comment.</param>
public sealed record ChatCommentDecision(ChatPreparedCommentState State);

/// <summary>What the user did with a comment that the chat prepared.</summary>
public enum ChatPreparedCommentState
{
    /// <summary>The comment waits for a decision of the user.</summary>
    Open = 0,

    /// <summary>The comment is a draft in the review of the user.</summary>
    InReview = 1,

    /// <summary>The provider confirmed the comment.</summary>
    Posted = 2,

    /// <summary>The user discarded the comment, or deleted it from the review.</summary>
    Discarded = 3,
}

/// <summary>The agent or the skill that the user selected for a message, as the conversation shows it later.</summary>
/// <param name="Id">The agent or the skill.</param>
/// <param name="Version">The version that the turn uses.</param>
/// <param name="Name">The name at the time of the message.</param>
public sealed record ChatMessageDefinition(Guid Id, int Version, string Name);

/// <summary>
///     The content of a message. ProPR stores it encrypted. A user message holds the text and the view context, an
///     assistant message the text and the tool calls, and a tool message the result of one call.
/// </summary>
/// <param name="Text">The text of a user message or an assistant message.</param>
/// <param name="ViewContext">The view context of a user message.</param>
/// <param name="ToolCalls">The tool calls of an assistant message.</param>
/// <param name="ToolResult">The result of a tool message.</param>
/// <param name="Reasoning">The reasoning before the tool calls of an assistant message, or null.</param>
/// <param name="Agent">The agent that the user selected for a user message, or null for "General".</param>
/// <param name="Skill">The skill that the user selected for a user message, or null.</param>
public sealed record ChatMessageContent(
    string? Text = null,
    ChatViewContext? ViewContext = null,
    IReadOnlyList<ChatToolCall>? ToolCalls = null,
    ChatToolResult? ToolResult = null,
    IReadOnlyList<ChatReasoning>? Reasoning = null,
    ChatMessageDefinition? Agent = null,
    ChatMessageDefinition? Skill = null);

/// <summary>The model and the usage of the model call that wrote an assistant message.</summary>
/// <param name="Model">The model of the call, or null when the model is not known.</param>
/// <param name="InputTokens">The input tokens of the call.</param>
/// <param name="OutputTokens">The output tokens of the call.</param>
/// <param name="EstimatedCostUsd">The estimated cost in US dollars, or null when the call had no price.</param>
public sealed record ChatMessageUsage(ChatModelReference? Model, long InputTokens, long OutputTokens, decimal? EstimatedCostUsd);

/// <summary>A stored message of a conversation with its complete content.</summary>
/// <param name="Id">The message.</param>
/// <param name="Sequence">The position of the message in the conversation, from 1.</param>
/// <param name="TurnId">The turn that wrote the message, or null.</param>
/// <param name="Role">Who wrote the message.</param>
/// <param name="Status">How the message ended.</param>
/// <param name="Content">The content of the message.</param>
/// <param name="Usage">The model and the usage of an assistant message, or null.</param>
/// <param name="ErrorCode">The code of the failure of a failed assistant message, or null.</param>
/// <param name="CreatedAt">When ProPR stored the message.</param>
/// <param name="CommentState">What the user did with the comment that a tool message holds; open for every other message.</param>
public sealed record ChatStoredMessage(
    Guid Id,
    int Sequence,
    Guid? TurnId,
    ChatMessageRole Role,
    ChatMessageStatus Status,
    ChatMessageContent Content,
    ChatMessageUsage? Usage,
    string? ErrorCode,
    DateTimeOffset CreatedAt,
    ChatPreparedCommentState CommentState = ChatPreparedCommentState.Open);

/// <summary>A comment that the chat prepared, as the panel shows it.</summary>
/// <param name="PullRequest">The pull request of the comment.</param>
/// <param name="RepositoryPath">The path of the repository.</param>
/// <param name="Kind"><c>comment</c>, <c>line</c>, <c>reply</c> or <c>status</c>, as a draft of a review names it.</param>
/// <param name="Text">The text, or null for a status.</param>
/// <param name="ThreadKey">The thread of a reply or a status, or null.</param>
/// <param name="Status">The new status of the thread, or null.</param>
/// <param name="Anchor">The lines of a comment on a changed file, or null.</param>
/// <param name="State">What the user did with the comment.</param>
/// <param name="ThreadText">For a reply or a status, the author and the beginning of the thread, or null.</param>
public sealed record ChatPreparedCommentView(
    ChatPullRequest PullRequest,
    string RepositoryPath,
    string Kind,
    string? Text,
    string? ThreadKey,
    string? Status,
    PullRequestLineCommentRequest? Anchor,
    ChatPreparedCommentState State,
    string? ThreadText)
{
    internal static ChatPreparedCommentView? From(ChatPreparedComment? comment, ChatPreparedCommentState state) =>
        comment is null
            ? null
            : new ChatPreparedCommentView(
                comment.PullRequest,
                comment.RepositoryPath,
                PullRequestReviewDrafts.KindOf(comment.Content.Action),
                comment.Content.Text,
                comment.Content.ThreadKey,
                comment.Content.Status,
                comment.Content.Anchor,
                state,
                comment.ThreadText);
}

/// <summary>A new message of a conversation.</summary>
/// <param name="TurnId">The turn that writes the message, or null.</param>
/// <param name="Role">Who wrote the message.</param>
/// <param name="Status">How the message ended.</param>
/// <param name="Content">The content of the message.</param>
/// <param name="Usage">The model and the usage of an assistant message, or null.</param>
/// <param name="ErrorCode">The code of the failure of a failed assistant message, or null.</param>
/// <param name="Id">
///     The identifier of the message, or null for a new one. A worker names the assistant message before the model call,
///     so the events of the call and the stored message carry the same identifier.
/// </param>
public sealed record ChatMessageAppend(
    Guid? TurnId,
    ChatMessageRole Role,
    ChatMessageStatus Status,
    ChatMessageContent Content,
    ChatMessageUsage? Usage = null,
    string? ErrorCode = null,
    Guid? Id = null);

/// <summary>The outcome of an append of a message.</summary>
public enum ChatMessageAppendOutcome
{
    /// <summary>ProPR stored the message.</summary>
    Appended = 0,

    /// <summary>The conversation does not exist or belongs to another user, so ProPR stored nothing.</summary>
    ConversationNotFound = 1,

    /// <summary>
    ///     The message of the user would start a new turn in a conversation that holds the maximum number of messages or of
    ///     text, so ProPR stored nothing.
    /// </summary>
    ConversationFull = 2,
}

/// <summary>The result of an append of a message.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Message">The stored message, when ProPR stored it.</param>
public sealed record ChatMessageAppendResult(ChatMessageAppendOutcome Outcome, ChatStoredMessage? Message);

/// <summary>A conversation with its stored messages and their complete content.</summary>
/// <param name="Conversation">The conversation.</param>
/// <param name="Messages">The messages in their order.</param>
public sealed record ChatStoredConversation(ChatConversationSummary Conversation, IReadOnlyList<ChatStoredMessage> Messages);

/// <summary>A message of a conversation as the panel shows it: the texts, the step of a tool call and the usage.</summary>
/// <param name="Id">The message.</param>
/// <param name="Sequence">The position of the message in the conversation, from 1.</param>
/// <param name="TurnId">The turn that wrote the message, or null.</param>
/// <param name="Role">Who wrote the message.</param>
/// <param name="Status">How the message ended.</param>
/// <param name="Text">The text of a user message or an assistant message, or null.</param>
/// <param name="ViewContext">The view context of a user message, or null.</param>
/// <param name="ToolName">The tool of a tool message, or null.</param>
/// <param name="ToolSummary">The description of the step of a tool message, or null.</param>
/// <param name="ToolOutcome">How the tool call of a tool message ended, or null.</param>
/// <param name="ToolDurationMs">How long the tool call of a tool message took in milliseconds, or null.</param>
/// <param name="ToolCharacters">The number of characters of the result of a tool message, or null.</param>
/// <param name="Usage">The model and the usage of an assistant message, or null.</param>
/// <param name="ErrorCode">The code of the failure of a failed assistant message, or null.</param>
/// <param name="CreatedAt">When ProPR stored the message.</param>
/// <param name="Agent">The agent that the user selected for a user message, or null for "General".</param>
/// <param name="Skill">The skill that the user selected for a user message, or null.</param>
/// <param name="Comment">The comment that the call of a tool message prepared, or null.</param>
public sealed record ChatMessageView(
    Guid Id,
    int Sequence,
    Guid? TurnId,
    ChatMessageRole Role,
    ChatMessageStatus Status,
    string? Text,
    ChatViewContext? ViewContext,
    string? ToolName,
    string? ToolSummary,
    ChatToolOutcome? ToolOutcome,
    long? ToolDurationMs,
    int? ToolCharacters,
    ChatMessageUsage? Usage,
    string? ErrorCode,
    DateTimeOffset CreatedAt,
    ChatMessageDefinition? Agent = null,
    ChatMessageDefinition? Skill = null,
    ChatPreparedCommentView? Comment = null)
{
    /// <summary>Returns the view of a stored message. The arguments of the tool calls and the results of the tools stay out.</summary>
    /// <param name="message">The stored message.</param>
    public static ChatMessageView From(ChatStoredMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new ChatMessageView(
            message.Id,
            message.Sequence,
            message.TurnId,
            message.Role,
            message.Status,
            message.Role == ChatMessageRole.Tool ? null : message.Content.Text,
            message.Role == ChatMessageRole.User ? message.Content.ViewContext : null,
            message.Content.ToolResult?.ToolName,
            message.Content.ToolResult?.Summary,
            message.Content.ToolResult?.Outcome,
            message.Content.ToolResult?.DurationMs,
            message.Content.ToolResult?.Result.Length,
            message.Usage,
            message.ErrorCode,
            message.CreatedAt,
            message.Content.Agent,
            message.Content.Skill,
            ChatPreparedCommentView.From(message.Content.ToolResult?.Comment, message.CommentState));
    }
}

/// <summary>A conversation with its messages as the panel shows them.</summary>
/// <param name="Conversation">The conversation.</param>
/// <param name="Messages">The messages in their order.</param>
public sealed record ChatConversationDetail(ChatConversationSummary Conversation, IReadOnlyList<ChatMessageView> Messages);

/// <summary>A new conversation.</summary>
/// <param name="TenantId">The tenant of the client.</param>
/// <param name="ClientId">The client.</param>
/// <param name="UserId">The user who owns the conversation.</param>
/// <param name="Kind">A general chat or a PR chat.</param>
/// <param name="PullRequest">The pull request of a PR chat, as the pull request list of the client stores it, or null.</param>
public sealed record ChatConversationCreate(
    Guid TenantId,
    Guid ClientId,
    Guid UserId,
    ChatConversationKind Kind,
    ChatPullRequest? PullRequest);

/// <summary>The filters and the page of a list of conversations.</summary>
/// <param name="Kind">Only conversations of this kind, or null for both kinds.</param>
/// <param name="PullRequest">Only PR chats of this pull request, or null.</param>
/// <param name="Limit">The most conversations of the page.</param>
/// <param name="Before">
///     The position after which the page starts: the time of the last message and the identifier of the last conversation
///     of the previous page, or null for the newest. Without an identifier, the page starts with the conversations whose
///     last message lies before the time.
/// </param>
/// <param name="Running">
///     True for only conversations with a queued or running turn, false for only conversations without one, or null for
///     both.
/// </param>
public sealed record ChatConversationQuery(
    ChatConversationKind? Kind,
    PullRequestIdentity? PullRequest,
    int Limit,
    ChatConversationCursor? Before,
    bool? Running = null);

/// <summary>
///     A position in the list of conversations, which is ordered by the time of the last message and then by the
///     identifier, both newest first. The identifier separates conversations whose last messages have the same time.
/// </summary>
/// <param name="LastMessageAt">The time of the last message of the conversation at the position.</param>
/// <param name="ConversationId">The conversation at the position, or null to start before the time.</param>
public sealed record ChatConversationCursor(DateTimeOffset LastMessageAt, Guid? ConversationId);

/// <summary>A pull request that the pull request list of a client lists, with the repository coordinates of its source.</summary>
/// <param name="ConnectionId">The SCM connection of the source.</param>
/// <param name="Repository">The repository coordinates of the source.</param>
/// <param name="PullRequest">The pull request as the list stores it.</param>
public sealed record ChatIndexedPullRequest(Guid ConnectionId, ChatRepository Repository, ChatPullRequest PullRequest);

/// <summary>How the API answers a refused request of a conversation.</summary>
public enum ChatRefusalKind
{
    /// <summary>The caller may not chat in the client: 403.</summary>
    Forbidden = 0,

    /// <summary>The state of the client or the conversation does not allow the request: 409.</summary>
    Conflict = 1,

    /// <summary>The client or the conversation does not exist for the caller: 404.</summary>
    NotFound = 2,

    /// <summary>The request breaks a rule: 400.</summary>
    Invalid = 3,

    /// <summary>The execution authority holds the request, and the caller repeats it later: 503 with <c>Retry-After</c>.</summary>
    Held = 4,
}

/// <summary>Why ProPR refused a request of a conversation.</summary>
/// <param name="Kind">How the API answers the refusal.</param>
/// <param name="Code">The code, as one of <see cref="ChatCodes" />, or null for an invalid request and an unknown client.</param>
/// <param name="Message">What the caller needs to know or correct.</param>
/// <param name="RetryAfter">After which time the caller repeats a held request, or null for another refusal.</param>
public sealed record ChatRefusal(ChatRefusalKind Kind, string? Code, string Message, TimeSpan? RetryAfter = null);

/// <summary>The result of a request of a conversation: the value, or the refusal.</summary>
/// <typeparam name="T">The type of the value.</typeparam>
/// <param name="Value">The value when ProPR carried out the request.</param>
/// <param name="Refusal">The refusal when ProPR refused the request.</param>
public sealed record ChatConversationResult<T>(T? Value, ChatRefusal? Refusal)
    where T : class
{
    /// <summary>The result of a request that ProPR carried out.</summary>
    /// <param name="value">The value.</param>
    public static ChatConversationResult<T> Done(T value) => new(value, null);

    /// <summary>The result of a request that ProPR refused.</summary>
    /// <param name="refusal">The refusal.</param>
    public static ChatConversationResult<T> Refused(ChatRefusal refusal) => new(null, refusal);
}

/// <summary>
///     A caller who passed the access checks of the chat in a client. <see cref="ChatConversationService.AuthorizeAsync" />
///     creates it, and every other request of a conversation takes it, so no request reaches the store without the checks.
/// </summary>
public sealed class ChatConversationGrant
{
    internal ChatConversationGrant(ChatAccess access, Guid userId)
    {
        this.Access = access;
        this.UserId = userId;
    }

    /// <summary>The passed access checks with the client and its tenant.</summary>
    public ChatAccess Access { get; }

    /// <summary>The client.</summary>
    public Guid ClientId => this.Access.Client.ClientId;

    /// <summary>The user who owns the conversations.</summary>
    public Guid UserId { get; }
}

/// <summary>The Data Protection purpose under which ProPR encrypts the conversations of a user.</summary>
public static class ChatConversationProtection
{
    /// <summary>Returns the purpose for the titles and messages of the conversations of one user.</summary>
    /// <param name="userId">The user who owns the conversations.</param>
    public static string Purpose(Guid userId) => $"ChatConversation:{userId:D}";
}
