// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Reads and changes the chat messages of comments that a review holds as drafts.</summary>
public sealed class ReviewDraftChatComments(ISecretProtectionCodec codec) : IReviewDraftChatComments
{
    /// <inheritdoc />
    public async Task<bool> TryLockOpenAsync(MeisterProPRDbContext db, Guid messageId, Guid userId, Guid clientId, CancellationToken ct) =>
        // The update changes nothing and locks the message.
        await db.ChatMessages
            .Where(message => message.Id == messageId &&
                              message.Role == ChatMessageRole.Tool &&
                              message.CommentState == null &&
                              message.Conversation!.UserId == userId &&
                              message.Conversation.ClientId == clientId)
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, (ChatPreparedCommentState?)null), ct)
            .ConfigureAwait(false) > 0;

    /// <inheritdoc />
    public async Task<PullRequestIdentity?> PullRequestOfAsync(MeisterProPRDbContext db, Guid messageId, Guid userId, CancellationToken ct) =>
        await this.PreparedAsync(db, messageId, userId, ct).ConfigureAwait(false) is { ToolResult.Comment.PullRequest: { } target }
            ? new PullRequestIdentity(target.Provider, target.HostBaseUrl, target.RepositoryId, target.Number)
            : null;

    /// <inheritdoc />
    public async Task MakeGeneralAsync(MeisterProPRDbContext db, Guid messageId, Guid userId, CancellationToken ct)
    {
        if (await this.PreparedAsync(db, messageId, userId, ct).ConfigureAwait(false) is not
            {
                ToolResult: { Comment: { Content.Action: PullRequestCommentAction.PostLine } comment } result
            } message)
        {
            return;
        }

        var general = comment with { Content = comment.Content with { Action = PullRequestCommentAction.Post, Anchor = null } };
        var text = ChatMessageContents.Protect(codec, message with { ToolResult = result with { Comment = general } }, userId);
        await db.ChatMessages.Where(row => row.Id == messageId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ContentProtected, text), ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task MarkPostedAsync(MeisterProPRDbContext db, Guid messageId, CancellationToken ct) =>
        db.ChatMessages
            .Where(message => message.Id == messageId)
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, ChatPreparedCommentState.Posted), ct);

    /// <inheritdoc />
    public Task MarkDiscardedAsync(MeisterProPRDbContext db, IReadOnlyCollection<Guid> messageIds, CancellationToken ct) =>
        db.ChatMessages
            .Where(message => messageIds.Contains(message.Id) &&
                              message.CommentState == null &&
                              !db.PullRequestReviewDrafts.Any(draft => draft.Id == message.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, ChatPreparedCommentState.Discarded), ct);

    private async Task<ChatMessageContent?> PreparedAsync(MeisterProPRDbContext db, Guid messageId, Guid userId, CancellationToken ct) =>
        await db.ChatMessages.Where(message => message.Id == messageId && message.Role == ChatMessageRole.Tool)
            .Select(message => message.ContentProtected)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) is { } text
            ? ChatMessageContents.Read(codec, text, userId)
            : null;
}
