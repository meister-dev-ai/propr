// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestView;

/// <summary>The drafts of reviews in PostgreSQL.</summary>
/// <remarks>
///     The content is JSON, encrypted under a purpose of the user. A draft whose content cannot be decrypted any more, for
///     example after the loss of a key, is left out of every answer, and the deletion of the review removes it. A transaction
///     that changes or deletes a draft and the message of the chat changes the draft first, so two of them never wait for
///     each other.
/// </remarks>
public sealed class PullRequestReviewDraftStore(
    IDbContextFactory<MeisterProPRDbContext> contexts,
    ISecretProtectionCodec codec,
    TimeProvider clock) : IPullRequestReviewDraftStore
{
    private static readonly JsonSerializerOptions ContentJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestReviewDraft>> ListAsync(PullRequestReviewKey key, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await Drafts(db, key)
            .AsNoTracking()
            .OrderBy(draft => draft.CreatedAt)
            .ThenBy(draft => draft.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var expired = this.ExpiredClaims();
        return
        [
            .. from row in rows
            let content = this.TryRead(row)
            where content is not null
            let state = row.State == PullRequestReviewDraftState.Posting && row.ClaimedAt < expired ? PullRequestReviewDraftState.Unconfirmed : row.State
            select new PullRequestReviewDraft(row.Id, state, content, row.CreatedAt, row.UpdatedAt),
        ];
    }

    /// <inheritdoc />
    public async Task<PullRequestReviewDraft> AddAsync(PullRequestReviewKey key, PullRequestReviewDraftContent content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await this.InsertAsync(db, key, Guid.NewGuid(), content, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PullRequestReviewDraft?> AddFromChatAsync(
        PullRequestReviewKey key,
        Guid chatMessageId,
        PullRequestReviewDraftContent content,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The update changes nothing and locks the message, so of two requests for the same comment the second one finds the
        // draft or the decision of the first one.
        var open = await db.ChatMessages
            .Where(message => message.Id == chatMessageId &&
                              message.Role == ChatMessageRole.Tool &&
                              message.CommentState == null &&
                              message.Conversation!.UserId == key.UserId &&
                              message.Conversation.ClientId == key.ClientId)
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, (ChatPreparedCommentState?)null), ct)
            .ConfigureAwait(false);
        if (open == 0 || await db.PullRequestReviewDrafts.AnyAsync(draft => draft.Id == chatMessageId, ct).ConfigureAwait(false))
        {
            return null;
        }

        // The draft posts to the pull request of the request, so the comment has to belong to the same one.
        if (await this.PreparedAsync(db, key.UserId, chatMessageId, ct).ConfigureAwait(false) is not { ToolResult.Comment.PullRequest: { } target } ||
            new PullRequestIdentity(target.Provider, target.HostBaseUrl, target.RepositoryId, target.Number).Key != key.Identity.Key)
        {
            return null;
        }

        await this.KeepPlaceAsync(db, key.UserId, chatMessageId, content, ct).ConfigureAwait(false);
        var added = await this.InsertAsync(db, key, chatMessageId, content, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return added;
    }

    /// <inheritdoc />
    public async Task<bool> UpdateAsync(PullRequestReviewKey key, PullRequestReviewDraft read, PullRequestReviewDraftContent content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(read);
        var text = this.Protect(key.UserId, content);
        var now = clock.GetUtcNow();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var updated = await this.NotPosting(Drafts(db, key))
            .Where(draft => draft.Id == read.Id && draft.UpdatedAt == read.UpdatedAt)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(draft => draft.ContentProtected, text)
                    .SetProperty(draft => draft.UpdatedAt, now)

                    // The end of an expired reservation must not replace the new content, so the reservation goes.
                    .SetProperty(
                        draft => draft.State,
                        draft => draft.State == PullRequestReviewDraftState.Posting ? PullRequestReviewDraftState.Unconfirmed : draft.State)
                    .SetProperty(draft => draft.ClaimId, (Guid?)null)
                    .SetProperty(draft => draft.ClaimedAt, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false) == 1;
        if (updated)
        {
            await this.KeepPlaceAsync(db, key.UserId, read.Id, content, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async Task<int> RemoveAsync(PullRequestReviewKey key, Guid? draftId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var count = await this.DiscardAsync(db, Drafts(db, key).Where(draft => draftId == null || draft.Id == draftId), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return count;
    }

    /// <inheritdoc />
    public async Task<PullRequestReviewDraftClaim?> ClaimAsync(PullRequestReviewKey key, Guid draftId, bool unconfirmed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await this.ClaimAsync(db, key, draftId, PullRequestReviewDraftState.InReview, ct).ConfigureAwait(false) ??
               (unconfirmed ? await this.ClaimAsync(db, key, draftId, PullRequestReviewDraftState.Unconfirmed, ct).ConfigureAwait(false) : null);
    }

    // A reservation that expired counts as unconfirmed.
    private async Task<PullRequestReviewDraftClaim?> ClaimAsync(
        MeisterProPRDbContext db,
        PullRequestReviewKey key,
        Guid draftId,
        PullRequestReviewDraftState state,
        CancellationToken ct)
    {
        var claim = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var inReview = state == PullRequestReviewDraftState.InReview;
        var claimed = await this.NotPosting(Drafts(db, key))
            .Where(draft => draft.Id == draftId && draft.State == PullRequestReviewDraftState.InReview == inReview)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(draft => draft.State, PullRequestReviewDraftState.Posting)
                    .SetProperty(draft => draft.ClaimId, claim)
                    .SetProperty(draft => draft.ClaimedAt, now),
                ct)
            .ConfigureAwait(false);
        if (claimed == 0)
        {
            return null;
        }

        var row = await Drafts(db, key).AsNoTracking().FirstOrDefaultAsync(draft => draft.ClaimId == claim, ct).ConfigureAwait(false);
        return row is not null && this.TryRead(row) is { } content ? new PullRequestReviewDraftClaim(key.UserId, draftId, claim, state, content) : null;
    }

    /// <inheritdoc />
    public async Task CompleteAsync(PullRequestReviewDraftClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // The comment exists at the provider, so the draft goes also when its reservation expired in the meantime. A draft
        // that the user changed since then stays, because it holds another text than the comment.
        await db.PullRequestReviewDrafts
            .Where(draft => draft.Id == claim.DraftId && draft.ClaimId == claim.ClaimId)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await db.ChatMessages
            .Where(message => message.Id == claim.DraftId)
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, ChatPreparedCommentState.Posted), ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(
        PullRequestReviewDraftClaim claim,
        PullRequestReviewDraftState state,
        PullRequestReviewDraftRefusal? refusal,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var text = this.Protect(claim.UserId, claim.Content with { Refusal = refusal ?? claim.Content.Refusal });
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.PullRequestReviewDrafts
            .Where(draft => draft.Id == claim.DraftId && draft.ClaimId == claim.ClaimId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(draft => draft.State, state)
                    .SetProperty(draft => draft.ClaimId, (Guid?)null)
                    .SetProperty(draft => draft.ClaimedAt, (DateTimeOffset?)null)
                    .SetProperty(draft => draft.ContentProtected, text),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var closed = await this.DiscardAsync(db, db.PullRequestReviewDrafts.OfPullRequestsClosedBefore(db, before), ct).ConfigureAwait(false);
        var unlisted = await this.DiscardAsync(db, db.PullRequestReviewDrafts.Where(draft => draft.UpdatedAt < before).OfUnlistedPullRequests(db), ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return closed + unlisted;
    }

    // Deletes drafts that no request posts. Only a draft that the chat prepared has the identifier of a chat message, which
    // then stores that the comment was discarded.
    private async Task<int> DiscardAsync(MeisterProPRDbContext db, IQueryable<PullRequestReviewDraftRecord> drafts, CancellationToken ct)
    {
        var ids = await this.NotPosting(drafts).Select(draft => draft.Id).ToListAsync(ct).ConfigureAwait(false);
        var count = await this.NotPosting(drafts).Where(draft => ids.Contains(draft.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // A request can have reserved or posted one of the drafts between the two statements. The message of a reserved draft
        // gets the decision of that request, and the message of a posted one has it already.
        await db.ChatMessages
            .Where(message => ids.Contains(message.Id) &&
                              message.CommentState == null &&
                              !db.PullRequestReviewDrafts.Any(draft => draft.Id == message.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, ChatPreparedCommentState.Discarded), ct)
            .ConfigureAwait(false);
        return count;
    }

    private async Task<ChatMessageContent?> PreparedAsync(MeisterProPRDbContext db, Guid userId, Guid messageId, CancellationToken ct) =>
        await db.ChatMessages.Where(message => message.Id == messageId && message.Role == ChatMessageRole.Tool)
            .Select(message => message.ContentProtected)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) is { } text
            ? ChatMessageContents.Read(codec, text, userId)
            : null;

    // The user can make a comment on lines a general comment. The message then holds no lines any more, so the conversation
    // shows the place of the comment that the user posts. The text stays the one that the model wrote.
    private async Task KeepPlaceAsync(MeisterProPRDbContext db, Guid userId, Guid messageId, PullRequestReviewDraftContent content, CancellationToken ct)
    {
        if (content.Action != PullRequestCommentAction.Post ||
            await this.PreparedAsync(db, userId, messageId, ct).ConfigureAwait(false) is not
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

    private static string Purpose(Guid userId) => $"PullRequestReviewDraft:{userId:D}";

    private static IQueryable<PullRequestReviewDraftRecord> Drafts(MeisterProPRDbContext db, PullRequestReviewKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return db.PullRequestReviewDrafts.Of(key.UserId, key.ClientId, key.Identity);
    }

    private async Task<PullRequestReviewDraft> InsertAsync(
        MeisterProPRDbContext db,
        PullRequestReviewKey key,
        Guid id,
        PullRequestReviewDraftContent content,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var row = new PullRequestReviewDraftRecord
        {
            Id = id,
            UserId = key.UserId,
            ClientId = key.ClientId,
            Provider = key.Identity.Provider,
            HostBaseUrl = key.Identity.HostKey,
            RepositoryId = key.Identity.RepositoryKey,
            Number = key.Identity.Number,
            State = PullRequestReviewDraftState.InReview,
            ContentProtected = this.Protect(key.UserId, content),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.PullRequestReviewDrafts.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PullRequestReviewDraft(row.Id, row.State, content, now, now);
    }

    private IQueryable<PullRequestReviewDraftRecord> NotPosting(IQueryable<PullRequestReviewDraftRecord> drafts)
    {
        var expired = this.ExpiredClaims();
        return drafts.Where(draft => draft.State != PullRequestReviewDraftState.Posting || draft.ClaimedAt < expired);
    }

    private DateTimeOffset ExpiredClaims() => clock.GetUtcNow() - PullRequestReviewDrafts.PostingTimeout;

    private string Protect(Guid userId, PullRequestReviewDraftContent content) =>
        codec.Protect(JsonSerializer.Serialize(content, ContentJson), Purpose(userId));

    private PullRequestReviewDraftContent? TryRead(PullRequestReviewDraftRecord row)
    {
        try
        {
            return JsonSerializer.Deserialize<PullRequestReviewDraftContent>(codec.Unprotect(row.ContentProtected, Purpose(row.UserId)), ContentJson);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}
