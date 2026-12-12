// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Creates, lists, reads, renames and deletes the conversations of a user in a client.</summary>
/// <remarks>
///     <para>
///         <see cref="AuthorizeAsync" /> runs the access checks of <see cref="ChatAvailabilityService.CheckAccessAsync" />
///         in their order: the licensed capability <c>ai-chat</c>, the chat policy of the tenant, a membership of the caller
///         in the client and the role of that membership. Every other method takes the grant that it returns, so the caller
///         checks the body of a request after the access checks and before the request reaches the store.
///     </para>
///     <para>
///         Creating a conversation also needs a usable chat model and a chat scope that is not empty, as the availability
///         reports them. The other requests need the access checks only, so a user reads, renames and deletes own
///         conversations while the client has no chat model or an empty chat scope.
///     </para>
///     <para>
///         A PR chat needs a pull request that the pull request list of the client lists in a repository of the chat scope.
///         ProPR stores the provider, the host and the repository of the list, not those of the request.
///     </para>
/// </remarks>
public sealed class ChatConversationService(
    IChatConversationStore conversations,
    IChatSettingsStore settings,
    ChatAvailabilityService availability,
    IUserAccountAuditLog audit)
{
    private const string ClientNotFoundMessage = "The client does not exist.";

    private static readonly ChatRefusal ConversationNotFound = new(
        ChatRefusalKind.NotFound,
        ChatCodes.ConversationNotFound,
        ChatCodes.ConversationNotFoundMessage);

    /// <summary>Runs the access checks of the chat for the caller in the client and returns the grant, or the refusal.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="userId">The calling user, or null for a caller without a user, who has no membership.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatConversationResult<ChatConversationGrant>> AuthorizeAsync(Guid clientId, Guid? userId, CancellationToken ct = default)
    {
        var access = await availability.CheckAccessAsync(clientId, userId, ct).ConfigureAwait(false);
        if (access is null)
        {
            return ChatConversationResult<ChatConversationGrant>.Refused(new ChatRefusal(ChatRefusalKind.NotFound, null, ClientNotFoundMessage));
        }

        // A caller without a user has no membership, so the access check refuses it.
        return access.Code is not null
            ? ChatConversationResult<ChatConversationGrant>.Refused(new ChatRefusal(ChatRefusalKind.Forbidden, access.Code, access.Message!))
            : ChatConversationResult<ChatConversationGrant>.Done(new ChatConversationGrant(access, userId!.Value));
    }

    /// <summary>Creates a general chat or a PR chat of the user in the client.</summary>
    /// <param name="grant">The grant of <see cref="AuthorizeAsync" />.</param>
    /// <param name="kind">The kind of the conversation; required.</param>
    /// <param name="pullRequest">The pull request of a PR chat; required for a PR chat and not allowed for a general chat.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatConversationResult<ChatConversationSummary>> CreateAsync(
        ChatConversationGrant grant,
        ChatConversationKind? kind,
        ChatPullRequestReference? pullRequest,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (ValidateCreate(kind, pullRequest) is { } invalid)
        {
            return ChatConversationResult<ChatConversationSummary>.Refused(invalid);
        }

        var answer = await availability.GetAsync(grant.Access, ct).ConfigureAwait(false);
        if (!answer.Available)
        {
            return ChatConversationResult<ChatConversationSummary>.Refused(new ChatRefusal(ChatRefusalKind.Conflict, answer.Code, answer.Message!));
        }

        ChatPullRequest? stored = null;
        if (kind == ChatConversationKind.PullRequest)
        {
            stored = await this.ResolvePullRequestAsync(grant.ClientId, pullRequest!, ct).ConfigureAwait(false);
            if (stored is null)
            {
                return ChatConversationResult<ChatConversationSummary>.Refused(
                    new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.PullRequestNotInScope, ChatCodes.PullRequestNotInScopeMessage));
            }
        }

        var created = await conversations.CreateAsync(
                new ChatConversationCreate(grant.Access.Client.TenantId, grant.ClientId, grant.UserId, kind!.Value, stored),
                ct)
            .ConfigureAwait(false);
        return ChatConversationResult<ChatConversationSummary>.Done(created);
    }

    /// <summary>Lists the conversations of the user in the client, newest last message first.</summary>
    /// <param name="grant">The grant of <see cref="AuthorizeAsync" />.</param>
    /// <param name="kind">Only conversations of this kind, or null.</param>
    /// <param name="pullRequest">Only PR chats of this pull request, or null or empty for every conversation.</param>
    /// <param name="limit">The most conversations of the page, from 1 to 100, or null for 50.</param>
    /// <param name="before">
    ///     The time of the last message of the last conversation of the previous page, or null for the first page.
    /// </param>
    /// <param name="beforeId">
    ///     The identifier of the last conversation of the previous page, with <paramref name="before" />. Without it, the
    ///     page starts with the conversations whose last message lies before <paramref name="before" />.
    /// </param>
    /// <param name="running">True for only conversations with a queued or running turn, false for only those without, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatConversationResult<IReadOnlyList<ChatConversationSummary>>> ListAsync(
        ChatConversationGrant grant,
        ChatConversationKind? kind,
        ChatPullRequestReference? pullRequest,
        int? limit,
        DateTimeOffset? before,
        Guid? beforeId,
        bool? running = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (limit is { } requested and (< 1 or > ChatConversationLimits.MaxPageSize))
        {
            return ChatConversationResult<IReadOnlyList<ChatConversationSummary>>.Refused(
                Invalid($"limit must be from 1 to {ChatConversationLimits.MaxPageSize}, not {requested}."));
        }

        if (beforeId is not null && before is null)
        {
            return ChatConversationResult<IReadOnlyList<ChatConversationSummary>>.Refused(
                Invalid("beforeId needs before: the lastMessageAt and the id of the last conversation of the previous page."));
        }

        var identity = pullRequest?.ToIdentity();
        if (pullRequest is { IsEmpty: false } && identity is null)
        {
            return ChatConversationResult<IReadOnlyList<ChatConversationSummary>>.Refused(
                Invalid("A filter by pull request needs provider, host, repository and number, and host must be an absolute address."));
        }

        var cursor = before is { } time ? new ChatConversationCursor(time, beforeId) : null;
        var query = new ChatConversationQuery(kind, identity, limit ?? ChatConversationLimits.DefaultPageSize, cursor, running);
        var listed = await conversations.ListAsync(grant.UserId, grant.ClientId, query, ct).ConfigureAwait(false);
        return ChatConversationResult<IReadOnlyList<ChatConversationSummary>>.Done(listed);
    }

    /// <summary>Returns a conversation of the user in the client with its messages.</summary>
    /// <param name="grant">The grant of <see cref="AuthorizeAsync" />.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatConversationResult<ChatConversationDetail>> GetAsync(
        ChatConversationGrant grant,
        Guid conversationId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var stored = await conversations.GetAsync(grant.UserId, grant.ClientId, conversationId, ct).ConfigureAwait(false);
        return stored is null
            ? ChatConversationResult<ChatConversationDetail>.Refused(ConversationNotFound)
            : ChatConversationResult<ChatConversationDetail>.Done(
                new ChatConversationDetail(stored.Conversation, [.. stored.Messages.Select(ChatMessageView.From)]));
    }

    /// <summary>
    ///     Gives a conversation of the user in the client a new title of 1 to 200 characters and at most 1,024 UTF-16 code
    ///     units.
    /// </summary>
    /// <param name="grant">The grant of <see cref="AuthorizeAsync" />.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="title">The new title.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatConversationResult<ChatConversationSummary>> RenameAsync(
        ChatConversationGrant grant,
        Guid conversationId,
        string? title,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (ChatConversationLimits.NormalizeTitle(title) is not { } normalized)
        {
            return ChatConversationResult<ChatConversationSummary>.Refused(
                Invalid(
                    $"title must hold 1 to {ChatConversationLimits.MaxTitleCharacters} characters and at most "
                    + $"{ChatConversationLimits.MaxTitleLength} UTF-16 code units."));
        }

        var renamed = await conversations.RenameAsync(grant.UserId, grant.ClientId, conversationId, normalized, ct).ConfigureAwait(false);
        return renamed is null
            ? ChatConversationResult<ChatConversationSummary>.Refused(ConversationNotFound)
            : ChatConversationResult<ChatConversationSummary>.Done(renamed);
    }

    /// <summary>
    ///     Deletes a conversation of the user in the client with its messages, and records
    ///     <c>user.chat_conversation_deleted</c>. Returns the refusal, or null when ProPR deleted the conversation.
    /// </summary>
    /// <param name="grant">The grant of <see cref="AuthorizeAsync" />.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatRefusal?> DeleteAsync(ChatConversationGrant grant, Guid conversationId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (!await conversations.DeleteAsync(grant.UserId, grant.ClientId, conversationId, ct).ConfigureAwait(false))
        {
            return ConversationNotFound;
        }

        audit.ChatConversationDeleted(grant.UserId, grant.ClientId, conversationId);
        return null;
    }

    /// <summary>Discards a prepared comment that waits for a decision. A comment with a decision stays as it is.</summary>
    /// <param name="grant">The access of the caller.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="messageId">The tool message that holds the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of the comment, or the refusal when the caller has no such comment.</returns>
    public async Task<ChatConversationResult<ChatCommentDecision>> DiscardCommentAsync(
        ChatConversationGrant grant,
        Guid conversationId,
        Guid messageId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return await conversations.DiscardCommentAsync(grant.UserId, grant.ClientId, conversationId, messageId, ct).ConfigureAwait(false) is { } state
            ? ChatConversationResult<ChatCommentDecision>.Done(new ChatCommentDecision(state))
            : ChatConversationResult<ChatCommentDecision>.Refused(ConversationNotFound);
    }

    private static ChatRefusal? ValidateCreate(ChatConversationKind? kind, ChatPullRequestReference? pullRequest) => kind switch
    {
        ChatConversationKind.General => pullRequest is { IsEmpty: false } ? Invalid("A general chat takes no pullRequest.") : null,
        ChatConversationKind.PullRequest => pullRequest?.ToIdentity() is null
            ? Invalid("A PR chat needs pullRequest with provider, host, repository and number, and host must be an absolute address.")
            : null,
        _ => Invalid("kind is required: general or pullRequest."),
    };

    private static ChatRefusal Invalid(string message) => new(ChatRefusalKind.Invalid, null, message);

    // The pull request is in the chat scope when a source of the pull request list of the client lists it in a repository
    // that an enabled SCM scope of the chat scope reaches. The scopes are resolved at the request, so a scope that an
    // administrator disabled or removed from the chat scope reaches nothing.
    private async Task<ChatPullRequest?> ResolvePullRequestAsync(Guid clientId, ChatPullRequestReference pullRequest, CancellationToken ct)
    {
        var indexed = await conversations.FindIndexedPullRequestsAsync(clientId, pullRequest.ToIdentity()!, ct).ConfigureAwait(false);
        if (indexed.Count == 0)
        {
            return null;
        }

        var stored = await settings.GetSettingsAsync(clientId, ct).ConfigureAwait(false);
        var scopes = ChatScopeResolution.ResolveScopes(stored.Scope, await settings.ListScopeCandidatesAsync(clientId, ct).ConfigureAwait(false));
        return indexed.FirstOrDefault(candidate => ChatScopeResolution.Reaches(scopes, candidate.ConnectionId, candidate.Repository))?.PullRequest;
    }
}
