// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Stores the conversations of the users with their messages.</summary>
/// <remarks>
///     <para>
///         The store encrypts the title and the content of each message separately under
///         <see cref="ChatConversationProtection.Purpose" /> of the owner, so appending a message rewrites no earlier
///         message, and returns them decrypted.
///     </para>
///     <para>
///         Every read and every change filters by the user who owns the conversation and by the client. The list, the read,
///         the rename and the deletion also require that the user holds the role Client user or Client administrator in
///         the client, so a user who lost the role finds no conversation of the client.
///     </para>
/// </remarks>
public interface IChatConversationStore
{
    /// <summary>
    ///     Returns every source of the pull request list of the client that lists the pull request, compared without case
    ///     and without a trailing slash of the host.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="pullRequest">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ChatIndexedPullRequest>> FindIndexedPullRequestsAsync(
        Guid clientId,
        PullRequestIdentity pullRequest,
        CancellationToken ct = default);

    /// <summary>Stores a new conversation without messages and returns it.</summary>
    /// <param name="conversation">The new conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatConversationSummary> CreateAsync(ChatConversationCreate conversation, CancellationToken ct = default);

    /// <summary>Returns the conversations of the user in the client, newest last message first.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The filters and the page.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ChatConversationSummary>> ListAsync(
        Guid userId,
        Guid clientId,
        ChatConversationQuery query,
        CancellationToken ct = default);

    /// <summary>Returns a conversation of the user in the client without its messages, or null.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatConversationSummary?> FindAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default);

    /// <summary>Returns a conversation of the user in the client with its messages, or null.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatStoredConversation?> GetAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default);

    /// <summary>Discards a prepared comment that waits for a decision of the user.</summary>
    /// <param name="userId">The user who owns the conversation.</param>
    /// <param name="clientId">The client of the conversation.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="messageId">The tool message that holds the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     What became of the comment, which is not discarded when it is in the review or posted already; null when the user
    ///     has no such message.
    /// </returns>
    Task<ChatPreparedCommentState?> DiscardCommentAsync(Guid userId, Guid clientId, Guid conversationId, Guid messageId, CancellationToken ct = default);

    /// <summary>Gives a conversation of the user in the client a new title and returns the conversation, or null.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="title">The new title.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatConversationSummary?> RenameAsync(
        Guid userId,
        Guid clientId,
        Guid conversationId,
        string title,
        CancellationToken ct = default);

    /// <summary>Deletes a conversation of the user in the client with its messages. Returns false when there is none.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> DeleteAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default);

    /// <summary>Appends a complete message to a conversation of the user in the client.</summary>
    /// <remarks>
    ///     A message of the user starts a new turn, and ProPR stores it only while the conversation accepts a new turn under
    ///     <see cref="ChatConversationLimits.AcceptsTurn" />. The first message of the user gives a conversation without a
    ///     title its title. The store adds the usage of an assistant message to the totals of the conversation, and its
    ///     model becomes the model of the last answer.
    /// </remarks>
    /// <param name="userId">The user who owns the conversation.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatMessageAppendResult> AppendMessageAsync(
        Guid userId,
        Guid clientId,
        Guid conversationId,
        ChatMessageAppend message,
        CancellationToken ct = default);

    /// <summary>
    ///     Deletes the conversations whose last message is older than the retention period of their tenant, or than
    ///     <paramref name="installationRetentionDays" /> for a tenant that sets none, in batches. Returns the number of
    ///     deleted conversations.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <param name="installationRetentionDays">The retention period of the installation in days.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<int> PurgeExpiredAsync(DateTimeOffset now, int installationRetentionDays, CancellationToken ct = default);
}
