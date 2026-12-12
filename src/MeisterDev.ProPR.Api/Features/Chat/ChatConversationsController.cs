// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Diagnostics;
using System.Globalization;
using MeisterDev.ProPR.Api.OpenApi;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>
///     The conversations of the caller in a client: create, list, read, rename and delete, send a message, read the events
///     of its answer and stop the answer.
/// </summary>
/// <remarks>
///     <para>
///         A conversation belongs to the user who created it, and only that user lists, reads, renames or deletes it. ProPR
///         answers a request for the conversation of another user with 404 and <c>conversation_not_found</c>, as for a
///         conversation that does not exist.
///     </para>
///     <para>
///         ProPR checks in this order: a role in the client, then the licensed capability <c>ai-chat</c>
///         (<c>chat_unlicensed</c>), the chat policy of the tenant (<c>chat_disabled</c>), a membership of the caller in the
///         client (<c>membership_required</c>) and the role Client user or Client administrator of that membership
///         (<c>chat_role</c>), each answered with 403. The body or the query is checked after them. A platform
///         administrator passes the role check of a request, so the checks of the membership decide for a platform
///         administrator. A tenant machine credential reaches none of these endpoints, because its allow-list holds no
///         chat operation.
///     </para>
///     <para>
///         The endpoints that return or accept a title, a message or the text of an answer are classified as own content:
///         a conversation belongs to its user, and nobody else reads it. The deletion of a conversation and the stop of an answer return
///         no title and no message and are classified as metadata. A platform administrator with an own membership in the
///         client uses the own conversations like every other member, without an elevation. A platform administrator
///         without an own membership gets <c>membership_required</c>, also under an elevation, because an elevation opens
///         no conversation.
///     </para>
/// </remarks>
[ApiController]
public sealed class ChatConversationsController(
    ChatConversationService? conversations = null,
    ChatTurnService? turns = null,
    ChatTurnEventFeed? events = null,
    IHostApplicationLifetime? lifetime = null)
    : ControllerBase
{
    private const string StartSequenceInvalidMessage =
        "The query parameter after and the header Last-Event-ID take the sequence of an event, a whole number of 0 or more.";

    /// <summary>Lists the conversations of the caller in the client.</summary>
    /// <remarks>
    ///     The list holds the conversations whose last message is newest first, each with its title, its kind, the pull
    ///     request of a PR chat, the time of its last message and its totals. <c>kind</c> filters by the kind, and
    ///     <c>provider</c>, <c>host</c>, <c>repository</c> and <c>number</c> together filter by the pull request of a PR
    ///     chat. <c>running=true</c> lists only conversations with a queued or running turn, and <c>running=false</c> only
    ///     those without one. Each conversation carries its queued or running turn as <c>runningTurn</c>, or null. A page
    ///     holds at most <c>limit</c> conversations; the next page takes the <c>lastMessageAt</c> and the <c>id</c> of the
    ///     last conversation as <c>before</c> and <c>beforeId</c>.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The filters and the page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The conversations.</response>
    /// <response code="400">
    ///     The limit lies outside 1 to 100, the filter by pull request lacks a part, <c>beforeId</c> comes without
    ///     <c>before</c>, or the query cannot be read.
    /// </response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, the installation lacks <c>ai-chat</c> (<c>chat_unlicensed</c>), the tenant
    ///     forbids chat (<c>chat_disabled</c>), the caller has no membership in the client (<c>membership_required</c>), or
    ///     the caller holds the role Client viewer (<c>chat_role</c>).
    /// </response>
    /// <response code="404">The client does not exist.</response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpGet("clients/{clientId:guid}/chat/conversations")]
    [TenantData(TenantDataAccess.OwnContent)]
    [ChatRequestBindingError(Subject = "The query")]
    [ProducesResponseType(typeof(IReadOnlyList<ChatConversationSummary>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> List(Guid clientId, [FromQuery] ChatConversationListQuery query, CancellationToken ct)
    {
        if (this.RefuseClient(clientId) is { } refusal)
        {
            return refusal;
        }

        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        if (ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext) is { } unreadable)
        {
            return unreadable;
        }

        var result = await conversations!.ListAsync(grant!, query.Kind, query.PullRequest, query.Limit, query.Before, query.BeforeId, query.Running, ct);
        return this.Answer(result, value => this.Ok(value));
    }

    /// <summary>Creates a general chat or a PR chat of the caller in the client.</summary>
    /// <remarks>
    ///     <para>
    ///         The body <c>{ "kind": "general" }</c> creates a general chat. The body
    ///         <c>{ "kind": "pullRequest", "pullRequest": { "provider", "host", "repository", "number" } }</c> creates a PR
    ///         chat, with <c>host</c> and <c>repository</c> as the pull request list returns them in <c>hostBaseUrl</c> and
    ///         <c>repositoryId</c>. The pull request list of the client has to list the pull request in a repository of the
    ///         chat scope, and the conversation stores the provider, the host and the repository of the list.
    ///     </para>
    ///     <para>
    ///         Creating a conversation needs the chat to be available: the client needs a chat model that it can use now
    ///         (<c>no_chat_model</c>) and a chat scope with an SCM scope or a ProCursor source (<c>scope_empty</c>). The new
    ///         conversation has no messages and no title.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="request">The kind and the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">The new conversation. The Location header holds the address of the conversation.</response>
    /// <response code="400">The kind is missing, a PR chat lacks a part of the pull request, a general chat names a pull request, or the body cannot be read.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist.</response>
    /// <response code="409">
    ///     The client has no usable chat model (<c>no_chat_model</c>), the chat scope is empty (<c>scope_empty</c>), or the
    ///     pull request list of the client does not list the pull request in a repository of the chat scope
    ///     (<c>pull_request_not_in_scope</c>).
    /// </response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpPost("clients/{clientId:guid}/chat/conversations")]
    [TenantData(TenantDataAccess.OwnContent)]
    [ChatRequestBindingError]
    [ProducesResponseType(typeof(ChatConversationSummary), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Create(Guid clientId, [FromBody] CreateChatConversationRequest? request, CancellationToken ct)
    {
        if (this.RefuseClient(clientId) is { } refusal)
        {
            return refusal;
        }

        // The access checks of the chat come before the body, so a caller who may not chat learns nothing from the body.
        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        if (ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext) is { } unreadable)
        {
            return unreadable;
        }

        var result = await conversations!.CreateAsync(grant!, request?.Kind, request?.PullRequest, ct);
        return this.Answer(result, value => this.CreatedAtAction(nameof(this.Get), new { clientId, conversationId = value.Id }, value));
    }

    /// <summary>Returns a conversation of the caller with its messages.</summary>
    /// <remarks>
    ///     The answer holds the conversation and its stored messages in their order: the texts of the user and of the
    ///     model, the view context of a message of the user, the tool and the description of each tool step, and the model
    ///     and the usage of each answer of the model. The arguments of the tool calls and the results of the tools stay
    ///     out. The queued or running turn of the conversation is <c>conversation.runningTurn</c>, with its id, its status
    ///     and the sequence of its newest event in <c>lastEventSequence</c>, or null.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The conversation with its messages.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist, or the conversation does not exist or belongs to another user (<c>conversation_not_found</c>).</response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpGet("clients/{clientId:guid}/chat/conversations/{conversationId:guid}")]
    [TenantData(TenantDataAccess.OwnContent)]
    [ProducesResponseType(typeof(ChatConversationDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Get(Guid clientId, Guid conversationId, CancellationToken ct)
    {
        if (this.RefuseClient(clientId) is { } refusal)
        {
            return refusal;
        }

        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        var result = await conversations!.GetAsync(grant!, conversationId, ct);
        return this.Answer(result, value => this.Ok(value));
    }

    /// <summary>Gives a conversation of the caller a new title.</summary>
    /// <remarks>
    ///     The body <c>{ "title": "..." }</c> holds 1 to 200 characters and at most 1,024 UTF-16 code units. ProPR replaces
    ///     every run of white space with one space and keeps the title in place of the title from the first message.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="request">The new title.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The conversation with the new title.</response>
    /// <response code="400">
    ///     The title is missing, empty, longer than 200 characters or longer than 1,024 UTF-16 code units, or the body cannot
    ///     be read.
    /// </response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist, or the conversation does not exist or belongs to another user (<c>conversation_not_found</c>).</response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpPatch("clients/{clientId:guid}/chat/conversations/{conversationId:guid}")]
    [TenantData(TenantDataAccess.OwnContent)]
    [ChatRequestBindingError]
    [ProducesResponseType(typeof(ChatConversationSummary), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Rename(
        Guid clientId,
        Guid conversationId,
        [FromBody] RenameChatConversationRequest? request,
        CancellationToken ct)
    {
        if (this.RefuseClient(clientId) is { } refusal)
        {
            return refusal;
        }

        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        if (ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext) is { } unreadable)
        {
            return unreadable;
        }

        var result = await conversations!.RenameAsync(grant!, conversationId, request?.Title, ct);
        return this.Answer(result, value => this.Ok(value));
    }

    /// <summary>Deletes a conversation of the caller with its messages.</summary>
    /// <remarks>ProPR deletes the conversation at once and records <c>user.chat_conversation_deleted</c> in the audit log.</remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">ProPR deleted the conversation.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist, or the conversation does not exist or belongs to another user (<c>conversation_not_found</c>).</response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpDelete("clients/{clientId:guid}/chat/conversations/{conversationId:guid}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Delete(Guid clientId, Guid conversationId, CancellationToken ct)
    {
        if (this.RefuseClient(clientId) is { } refusal)
        {
            return refusal;
        }

        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        var notDeleted = await conversations!.DeleteAsync(grant!, conversationId, ct);
        return notDeleted is null ? this.NoContent() : this.Refused(notDeleted);
    }

    /// <summary>Discards a comment that the chat prepared and that waits for a decision of the caller.</summary>
    /// <remarks>
    ///     To post a prepared comment, the caller adds it to the review of the pull request with
    ///     <c>POST /clients/{clientId}/pull-requests/view/review-drafts</c> and the id of its message as <c>chatMessageId</c>,
    ///     and posts the draft or the review. A comment that is in the review, posted or discarded already stays as it is.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="messageId">The tool message that holds the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">What became of the comment. The state is <c>discarded</c>, <c>inReview</c> or <c>posted</c>.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist, or the caller has no conversation with this comment (<c>conversation_not_found</c>).</response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpDelete("clients/{clientId:guid}/chat/conversations/{conversationId:guid}/comments/{messageId:guid}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(ChatCommentDecision), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> DiscardComment(Guid clientId, Guid conversationId, Guid messageId, CancellationToken ct)
    {
        if (this.RefuseClient(clientId) is { } refusal)
        {
            return refusal;
        }

        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        return this.Answer(await conversations!.DiscardCommentAsync(grant!, conversationId, messageId, ct), this.Ok);
    }

    /// <summary>Sends a message of the caller and queues the turn that answers it.</summary>
    /// <remarks>
    ///     <para>
    ///         The body is <c>{ "text": "...", "modelId": "...", "viewContext": { "tab": "changes", "path": "src/cart.ts",
    ///         "startLine": 10, "endLine": 20 } }</c>. Without <c>modelId</c>, the default chat model of the client answers.
    ///         ProPR stores the message and the queued turn and answers 202 with the ids of the turn and the message and the
    ///         path of the event stream of the turn as <c>eventsUrl</c>, before the model answers. A worker of the control
    ///         plane runs the turn in the background, also when no browser follows it, and the conversation read shows the
    ///         answer when the turn has ended.
    ///     </para>
    ///     <para>
    ///         Sending a message needs the chat to be available (<c>no_chat_model</c>, <c>scope_empty</c>), a chat model of
    ///         the client (<c>model_not_allowed</c>) and budget below the hard caps of the client and the tenant
    ///         (<c>budget_exhausted</c>). An agent or a skill that the message selects has to apply in the client
    ///         (<c>agent_not_available</c>, <c>skill_not_available</c>). The turn uses the versions of the instructions,
    ///         skills and the agent at the time of the message. A conversation has at most one queued or running turn (<c>turn_running</c>).
    ///         When the host registers an execution authority, the authority also has to admit the turn
    ///         (<c>admission_held</c>, <c>execution_refused</c>).
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="request">The text, the model, the view context, the agent and the skill.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="202">ProPR stored the message and queued the turn.</response>
    /// <response code="400">
    ///     The text is empty or longer than 16,000 characters, the id of the model, the agent or the skill is no GUID, the
    ///     view context is malformed, or the body cannot be read (<c>message_invalid</c>).
    /// </response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist, or the conversation does not exist or belongs to another user (<c>conversation_not_found</c>).</response>
    /// <response code="409">
    ///     The client has no usable chat model (<c>no_chat_model</c>), the chat scope is empty (<c>scope_empty</c>), the
    ///     model is no chat model of the client (<c>model_not_allowed</c>), the agent does not apply in the client
    ///     (<c>agent_not_available</c>), the skill does not apply in the client or the agent does not offer it
    ///     (<c>skill_not_available</c>), a hard cap of the budget is reached (<c>budget_exhausted</c>), the conversation is full (<c>conversation_full</c>), it has a queued or running
    ///     turn (<c>turn_running</c>), or the execution authority refused the turn (<c>execution_refused</c>).
    /// </response>
    /// <response code="503">
    ///     The execution authority holds the turn (<c>admission_held</c>), and the caller sends the message again after the
    ///     seconds in <c>Retry-After</c>. Without a code, the installation has no database, so there are no conversations.
    /// </response>
    [HttpPost("clients/{clientId:guid}/chat/conversations/{conversationId:guid}/messages")]
    [TenantData(TenantDataAccess.OwnContent)]
    [ChatRequestBindingError(Code = ChatCodes.MessageInvalid)]
    [ProducesResponseType(typeof(ChatTurnAccepted), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SendMessage(
        Guid clientId,
        Guid conversationId,
        [FromBody] SendChatMessageRequest? request,
        CancellationToken ct)
    {
        if (this.RefuseClient(clientId, turns) is { } refusal)
        {
            return refusal;
        }

        // The access checks of the chat come before the body, so a caller who may not chat learns nothing from the body.
        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        if (ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext) is { } unreadable)
        {
            return unreadable;
        }

        var traceParent = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null;
        var draft = new ChatMessageDraft(request?.Text, request?.ModelId, request?.ViewContext, request?.AgentId, request?.SkillId);
        var result = await turns!.SendAsync(grant!, conversationId, draft, traceParent, ct);
        return this.Answer(result, value => this.StatusCode(StatusCodes.Status202Accepted, value));
    }

    /// <summary>Stops the queued or running turn of a conversation of the caller.</summary>
    /// <remarks>
    ///     ProPR sets the stop flag of the turn on whichever instance receives the request. A queued turn ends at once
    ///     without a model call. A running turn stops within about three seconds. The model call returns no text before its
    ///     answer, so a stop during the call stores a stopped message without text. A stop that arrives after the answer and
    ///     before ProPR stores it stores the answer as a stopped message. Closing the panel or the browser stops no turn.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="202">ProPR stopped the queued turn or set the stop flag of the running turn.</response>
    /// <response code="204">The conversation has no queued or running turn.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist, or the conversation does not exist or belongs to another user (<c>conversation_not_found</c>).</response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpPost("clients/{clientId:guid}/chat/conversations/{conversationId:guid}/stop")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(ChatTurnStopAccepted), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Stop(Guid clientId, Guid conversationId, CancellationToken ct)
    {
        if (this.RefuseClient(clientId, turns) is { } refusal)
        {
            return refusal;
        }

        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        var result = await turns!.StopAsync(grant!, conversationId, ct);
        if (result.Refusal is { } stopRefused)
        {
            return this.Refused(stopRefused);
        }

        return result.Value is { } stopped ? this.StatusCode(StatusCodes.Status202Accepted, stopped) : this.NoContent();
    }

    /// <summary>Streams the events of a turn of a conversation of the caller.</summary>
    /// <remarks>
    ///     <para>
    ///         The answer is a stream of server-sent events with <c>Content-Type: text/event-stream</c>. Each event carries
    ///         its sequence in the turn as <c>id</c>, its type as <c>event</c> and its data as JSON in <c>data</c>. The stream
    ///         starts after the sequence in the header <c>Last-Event-ID</c> or, without the header, after the query parameter
    ///         <c>after</c>. It writes the stored events after that sequence and then each new event of the turn, and it ends
    ///         after the final event <c>turn.completed</c>, <c>turn.stopped</c> or <c>turn.failed</c>. After 15 seconds
    ///         without an event, the stream writes the comment line <c>: keep-alive</c>. When the instance stops, the stream
    ///         ends without a final event, and the client reconnects with <c>Last-Event-ID</c>. When the turn has ended and
    ///         the sequence is the one of its final event or a later one, ProPR answers <c>204</c>, which ends the reconnects
    ///         of a browser.
    ///     </para>
    ///     <para>
    ///         The purge of the chat deletes the events of a turn from 15 minutes after its end. For such a turn, the stream
    ///         writes one final event built from the turn with the sequence of the deleted final event, and the conversation
    ///         read returns the stored answer.
    ///     </para>
    ///     <para>
    ///         With <c>Accept: application/json</c> and without <c>text/event-stream</c>, ProPR returns the stored events
    ///         after the sequence as <c>{ "events": [...], "ended": true|false }</c> without waiting for further events.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="turnId">The turn.</param>
    /// <param name="after">The sequence of the last event that the caller received; without a value, 0 for every event.</param>
    /// <param name="lastEventId">The sequence of the last event that a reconnecting client received. It takes precedence over <c>after</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The event stream, or the stored events as JSON.</response>
    /// <response code="204">The turn has ended, and the caller already received its final event.</response>
    /// <response code="400"><c>after</c> or <c>Last-Event-ID</c> is no whole number of 0 or more, or the query cannot be read.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">
    ///     The client does not exist, the conversation does not exist or belongs to another user
    ///     (<c>conversation_not_found</c>), or the turn does not exist in the conversation (<c>turn_not_found</c>).
    /// </response>
    /// <response code="503">The installation has no database, so there are no conversations.</response>
    [HttpGet("clients/{clientId:guid}/chat/conversations/{conversationId:guid}/turns/{turnId:guid}/events")]
    [TenantData(TenantDataAccess.OwnContent)]
    [ChatRequestBindingError(Subject = "The query")]
    [ProducesEventStream]
    [ProducesResponseType(typeof(ChatTurnEventPage), StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Events(
        Guid clientId,
        Guid conversationId,
        Guid turnId,
        [FromQuery] int? after,
        [FromHeader(Name = "Last-Event-ID")] string? lastEventId,
        CancellationToken ct)
    {
        if (this.RefuseClient(clientId, events) is { } refusal)
        {
            return refusal;
        }

        var (grant, refused) = await this.AuthorizeAsync(clientId, ct);
        if (refused is not null)
        {
            return refused;
        }

        if (ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext) is { } unreadable)
        {
            return unreadable;
        }

        if (StartSequence(after, lastEventId) is not { } start)
        {
            return this.BadRequest(new ChatErrorResponse(StartSequenceInvalidMessage));
        }

        if (WantsJson(this.Request))
        {
            var page = await events!.ReadAsync(grant!, conversationId, turnId, start, ct);
            return this.Answer(page, value => this.Ok(value));
        }

        // A stop of the instance ends the stream, so a deployment does not wait for the end of every open stream.
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime?.ApplicationStopping ?? CancellationToken.None);
        var opened = await events!.OpenAsync(grant!, conversationId, turnId, start, reading.Token);
        if (opened.Refusal is { } notFound)
        {
            return this.Refused(notFound);
        }

        using var stream = opened.Value!;
        if (stream.HasNothingToSend)
        {
            // A browser reconnects after the end of every stream, and the status 204 ends that.
            return this.NoContent();
        }

        await this.WriteStreamAsync(stream, reading.Token);
        return new EmptyResult();
    }

    // The headers go out before the first event, so the client sees the stream open while the turn is still queued. The
    // response is not buffered, and the host does not compress the media type, so each event reaches the client when it
    // is written.
    private async Task WriteStreamAsync(ChatTurnEventStream stream, CancellationToken ct)
    {
        var response = this.Response;
        response.ContentType = ChatTurnEventStreamWriter.MediaType;
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        this.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        var writer = new ChatTurnEventStreamWriter(response.Body);
        try
        {
            await response.StartAsync(ct);
            await foreach (var item in stream.ReadAllAsync(ct))
            {
                if (item.Event is { } turnEvent)
                {
                    await writer.WriteEventAsync(turnEvent, ct);
                }
                else
                {
                    await writer.WriteKeepAliveAsync(ct);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException && ct.IsCancellationRequested)
        {
            // The client closed the connection or the instance stops. The client reconnects with the last id it received.
        }
    }

    // The header of a reconnecting client takes precedence over the query parameter of its first request.
    private static int? StartSequence(int? after, string? lastEventId)
    {
        if (!string.IsNullOrWhiteSpace(lastEventId))
        {
            return int.TryParse(lastEventId.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var last) ? last : null;
        }

        return after is null or >= 0 ? after ?? 0 : null;
    }

    // The JSON form serves clients that cannot read a stream. A client that lists the stream gets the stream.
    private static bool WantsJson(HttpRequest request)
    {
        // A quality of zero excludes a media type.
        var accept = request.GetTypedHeaders().Accept.Where(type => type.Quality != 0).ToList();
        return accept.Any(type => type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
               && !accept.Any(type => type.MediaType.Equals(ChatTurnEventStreamWriter.MediaType, StringComparison.OrdinalIgnoreCase));
    }

    // Runs the access checks of the chat. A platform administrator passes them through an own membership like every
    // other member, so the elevations of platform administrators play no part here.
    private async Task<(ChatConversationGrant? Grant, IActionResult? Refusal)> AuthorizeAsync(Guid clientId, CancellationToken ct)
    {
        var result = await conversations!.AuthorizeAsync(clientId, AuthHelpers.GetUserId(this.HttpContext), ct);
        return result.Refusal is { } refusal ? (null, this.Refused(refusal)) : (result.Value, null);
    }

    private IActionResult Answer<T>(ChatConversationResult<T> result, Func<T, IActionResult> done)
        where T : class =>
        result.Refusal is { } refusal ? this.Refused(refusal) : done(result.Value!);

    private IActionResult Refused(ChatRefusal refusal) => refusal.Kind switch
    {
        ChatRefusalKind.Forbidden => this.StatusCode(StatusCodes.Status403Forbidden, new ChatErrorResponse(refusal.Message, refusal.Code)),
        ChatRefusalKind.Conflict => this.Conflict(new ChatErrorResponse(refusal.Message, refusal.Code)),
        ChatRefusalKind.NotFound => this.NotFound(new ChatErrorResponse(refusal.Message, refusal.Code)),
        ChatRefusalKind.Held => this.Held(refusal),
        _ => this.BadRequest(new ChatErrorResponse(refusal.Message, refusal.Code)),
    };

    private ObjectResult Held(ChatRefusal refusal)
    {
        // The header holds whole seconds, and a rounded-down value would lead to a request that ProPR holds again.
        var seconds = Math.Max(1, (long)Math.Ceiling(refusal.RetryAfter?.TotalSeconds ?? 1));
        this.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return this.StatusCode(StatusCodes.Status503ServiceUnavailable, new ChatErrorResponse(refusal.Message, refusal.Code));
    }

    private IActionResult? RefuseClient(Guid clientId, object? service) =>
        this.RefuseClient(clientId) ?? (service is null ? this.NoDatabase() : null);

    private IActionResult? RefuseClient(Guid clientId)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is null && !AuthHelpers.IsAdmin(this.HttpContext))
        {
            return this.Unauthorized();
        }

        if (AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientViewer) is { } forbidden)
        {
            return forbidden;
        }

        return conversations is null ? this.NoDatabase() : null;
    }

    private ObjectResult NoDatabase() =>
        this.StatusCode(
            StatusCodes.Status503ServiceUnavailable,
            new ChatErrorResponse("The installation has no database, so there are no conversations.", null));
}
