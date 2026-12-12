// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Keeps the conversations of the users in PostgreSQL, with the titles and messages encrypted per user.</summary>
/// <remarks>
///     <para>
///         The store encrypts the title and the content of each message with <see cref="ISecretProtectionCodec" /> under
///         <see cref="ChatConversationProtection.Purpose" /> of the owner. The content of a message is stored as JSON. A
///         title or a message that the key ring cannot decrypt any more reads as absent, so the user can still list and
///         delete the conversation.
///     </para>
///     <para>
///         An append locks the row of the conversation, so two appends to one conversation get consecutive positions and
///         the totals of the conversation count both. The purge skips a conversation whose row an append holds.
///     </para>
/// </remarks>
public sealed class ChatConversationStore(MeisterProPRDbContext db, ISecretProtectionCodec codec, TimeProvider? time = null)
    : IChatConversationStore
{
    private const int PurgeBatchSize = 500;

    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChatIndexedPullRequest>> FindIndexedPullRequestsAsync(
        Guid clientId,
        PullRequestIdentity pullRequest,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        var provider = pullRequest.Provider;
        var host = pullRequest.HostKey;
        var hostWithSlash = host + "/";
        var repository = pullRequest.RepositoryKey;
        var number = pullRequest.Number;
        var sources = await db.PullRequestIndexSources.AsNoTracking()
            .Where(source => source.ClientId == clientId
                             && source.Provider == provider
                             && source.RepositoryId.ToLower() == repository
                             && (source.HostBaseUrl.ToLower() == host || source.HostBaseUrl.ToLower() == hostWithSlash)
                             && db.PullRequestIndexEntries.Any(entry => entry.SourceId == source.Id && entry.Number == number))
            .OrderBy(source => source.CreatedAt)
            .Select(source => new
            {
                source.ConnectionId,
                source.Provider,
                source.HostBaseUrl,
                source.ProviderScopePath,
                source.ProviderProjectKey,
                source.RepositoryId,
                source.DisplayPath,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. sources.Select(source => new ChatIndexedPullRequest(
                source.ConnectionId,
                new ChatRepository(source.ProviderScopePath, source.ProviderProjectKey, source.RepositoryId, source.DisplayPath),
                new ChatPullRequest(source.Provider, source.HostBaseUrl, source.RepositoryId, number))),
        ];
    }

    /// <inheritdoc />
    public async Task<ChatConversationSummary> CreateAsync(ChatConversationCreate conversation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        var now = this.Clock.GetUtcNow();
        var record = new ChatConversationRecord
        {
            Id = Guid.NewGuid(),
            TenantId = conversation.TenantId,
            ClientId = conversation.ClientId,
            UserId = conversation.UserId,
            Kind = conversation.Kind,
            PullRequestProvider = conversation.PullRequest?.Provider,
            PullRequestHostBaseUrl = conversation.PullRequest?.HostBaseUrl,
            PullRequestRepositoryId = conversation.PullRequest?.RepositoryId,
            PullRequestNumber = conversation.PullRequest?.Number,
            CreatedAt = now,
            LastMessageAt = now,
        };
        db.ChatConversations.Add(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return this.Summary(record);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The page and the queued or running turns of its conversations are read in one repeatable-read transaction, so a
    ///     turn that starts or ends between the two reads does not produce a conversation whose running turn contradicts the
    ///     filter <c>running</c> or its message count.
    /// </remarks>
    public async Task<IReadOnlyList<ChatConversationSummary>> ListAsync(
        Guid userId,
        Guid clientId,
        ChatConversationQuery query,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var snapshot = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false)
            : null;
        var conversations = this.Visible(userId, clientId).AsNoTracking();
        if (query.Kind is { } kind)
        {
            conversations = conversations.Where(conversation => conversation.Kind == kind);
        }

        if (query.PullRequest is { } pullRequest)
        {
            ScmProvider? provider = pullRequest.Provider;
            int? number = pullRequest.Number;
            var host = pullRequest.HostKey;
            var hostWithSlash = host + "/";
            var repository = pullRequest.RepositoryKey;
            conversations = conversations.Where(conversation =>
                conversation.PullRequestProvider == provider
                && conversation.PullRequestNumber == number
                && conversation.PullRequestRepositoryId!.ToLower() == repository
                && (conversation.PullRequestHostBaseUrl!.ToLower() == host || conversation.PullRequestHostBaseUrl!.ToLower() == hostWithSlash));
        }

        if (query.Before is { ConversationId: { } beforeId } cursor)
        {
            // The list is ordered by the time of the last message and then by the identifier, so the page continues after
            // the conversation of the cursor also among conversations whose last messages have the same time.
            var utcBefore = cursor.LastMessageAt.ToUniversalTime();
            conversations = db.Database.IsRelational()
                ? conversations.Where(conversation => EF.Functions.LessThan(
                    ValueTuple.Create(conversation.LastMessageAt, conversation.Id),
                    ValueTuple.Create(utcBefore, beforeId)))
                : conversations.Where(conversation => conversation.LastMessageAt < utcBefore
                                                      || (conversation.LastMessageAt == utcBefore && conversation.Id.CompareTo(beforeId) < 0));
        }
        else if (query.Before is { } before)
        {
            var utcBefore = before.LastMessageAt.ToUniversalTime();
            conversations = conversations.Where(conversation => conversation.LastMessageAt < utcBefore);
        }

        if (query.Running is { } running)
        {
            var active = this.ActiveTurns();
            conversations = running
                ? conversations.Where(conversation => active.Any(turn => turn.ConversationId == conversation.Id))
                : conversations.Where(conversation => !active.Any(turn => turn.ConversationId == conversation.Id));
        }

        var records = await conversations
            .OrderByDescending(conversation => conversation.LastMessageAt)
            .ThenByDescending(conversation => conversation.Id)
            .Take(query.Limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var ids = records.Select(record => record.Id).ToList();
        var turns = await this.ActiveTurns()
            .AsNoTracking()
            .Where(turn => ids.Contains(turn.ConversationId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (snapshot is not null)
        {
            await snapshot.CommitAsync(ct).ConfigureAwait(false);
        }

        var byConversation = turns.GroupBy(turn => turn.ConversationId).ToDictionary(group => group.Key, group => group.First());
        return [.. records.Select(record => this.Summary(record, byConversation.GetValueOrDefault(record.Id)))];
    }

    /// <inheritdoc />
    public async Task<ChatConversationSummary?> FindAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default)
    {
        var record = await this.Visible(userId, clientId).AsNoTracking()
            .FirstOrDefaultAsync(conversation => conversation.Id == conversationId, ct)
            .ConfigureAwait(false);
        return record is null
            ? null
            : this.Summary(
                record,
                await this.ActiveTurns().AsNoTracking()
                    .FirstOrDefaultAsync(turn => turn.ConversationId == conversationId, ct)
                    .ConfigureAwait(false));
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The conversation and its messages are read in one repeatable-read transaction, so an append between the two
    ///     reads does not produce messages that the totals of the conversation leave out.
    /// </remarks>
    public async Task<ChatStoredConversation?> GetAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default)
    {
        await using var snapshot = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false)
            : null;
        var record = await this.Visible(userId, clientId).AsNoTracking()
            .FirstOrDefaultAsync(conversation => conversation.Id == conversationId, ct)
            .ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        var messages = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversationId)
            .OrderBy(message => message.Sequence)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var inReview = await db.PullRequestReviewDrafts.AsNoTracking()
            .Where(draft => draft.UserId == userId && db.ChatMessages.Any(message => message.Id == draft.Id && message.ConversationId == conversationId))
            .Select(draft => draft.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var turn = await this.ActiveTurns().AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.ConversationId == conversationId, ct)
            .ConfigureAwait(false);
        if (snapshot is not null)
        {
            await snapshot.CommitAsync(ct).ConfigureAwait(false);
        }

        return new ChatStoredConversation(
            this.Summary(record, turn),
            [.. messages.Select(message => this.Message(message, ChatMessageContents.Read(codec, message.ContentProtected, userId), inReview))]);
    }

    /// <inheritdoc />
    public async Task<ChatPreparedCommentState?> DiscardCommentAsync(
        Guid userId,
        Guid clientId,
        Guid conversationId,
        Guid messageId,
        CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var comment = db.ChatMessages.Where(message => message.Id == messageId &&
                                                       message.ConversationId == conversationId &&
                                                       message.Role == ChatMessageRole.Tool &&
                                                       this.Visible(userId, clientId).Any(conversation => conversation.Id == message.ConversationId));

        // The first update changes nothing and locks the message. The second one is a statement of its own, so it sees the
        // draft of a request that held the lock before.
        if (await comment.ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, message => message.CommentState), ct)
                .ConfigureAwait(false) == 0)
        {
            return null;
        }

        var content = await comment.Select(message => message.ContentProtected).FirstAsync(ct).ConfigureAwait(false);
        if (ChatMessageContents.Read(codec, content, userId).ToolResult?.Comment is null)
        {
            return null;
        }

        await comment
            .Where(message => message.CommentState == null && !db.PullRequestReviewDrafts.Any(draft => draft.Id == message.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.CommentState, ChatPreparedCommentState.Discarded), ct)
            .ConfigureAwait(false);
        var state = await comment.Select(message => message.CommentState).FirstAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return state ?? ChatPreparedCommentState.InReview;
    }

    /// <inheritdoc />
    public async Task<ChatConversationSummary?> RenameAsync(
        Guid userId,
        Guid clientId,
        Guid conversationId,
        string title,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        this.DetachTracked(conversationId);
        var record = await this.Visible(userId, clientId)
            .FirstOrDefaultAsync(conversation => conversation.Id == conversationId, ct)
            .ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        record.TitleProtected = codec.Protect(title, ChatConversationProtection.Purpose(userId));
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The user or the purge deleted the conversation after the read.
            return null;
        }

        var turn = await this.ActiveTurns().AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.ConversationId == conversationId, ct)
            .ConfigureAwait(false);
        return this.Summary(record, turn);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default)
    {
        var conversation = this.Visible(userId, clientId).Where(row => row.Id == conversationId);
        if (db.Database.IsRelational())
        {
            // The messages, the turns and their events follow through the cascading foreign keys.
            return await conversation.ExecuteDeleteAsync(ct).ConfigureAwait(false) > 0;
        }

        var record = await conversation.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (record is null)
        {
            return false;
        }

        var turnIds = await db.ChatTurns.Where(turn => turn.ConversationId == conversationId).Select(turn => turn.Id).ToListAsync(ct).ConfigureAwait(false);
        db.ChatTurnEvents.RemoveRange(await db.ChatTurnEvents.Where(turnEvent => turnIds.Contains(turnEvent.TurnId)).ToListAsync(ct).ConfigureAwait(false));
        db.ChatTurns.RemoveRange(await db.ChatTurns.Where(turn => turn.ConversationId == conversationId).ToListAsync(ct).ConfigureAwait(false));
        db.ChatMessages.RemoveRange(await db.ChatMessages.Where(message => message.ConversationId == conversationId).ToListAsync(ct).ConfigureAwait(false));
        db.ChatConversations.Remove(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<ChatMessageAppendResult> AppendMessageAsync(
        Guid userId,
        Guid clientId,
        Guid conversationId,
        ChatMessageAppend message,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(message.Content);
        var relational = db.Database.IsRelational();

        // A caller that writes the message together with other rows, such as the turn of the message, holds the
        // transaction, and the append takes part in it.
        await using var transaction = relational && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
            : null;

        this.DetachTracked(conversationId);

        // The raw query is executed as written, so the lock applies to the row that the store changes below.
        var record = relational
            ? (await db.ChatConversations
                .FromSqlInterpolated(
                    $"SELECT * FROM chat_conversations WHERE id = {conversationId} AND user_id = {userId} AND client_id = {clientId} FOR UPDATE")
                .ToListAsync(ct)
                .ConfigureAwait(false)).SingleOrDefault()
            : await db.ChatConversations
                .FirstOrDefaultAsync(row => row.Id == conversationId && row.UserId == userId && row.ClientId == clientId, ct)
                .ConfigureAwait(false);
        if (record is null)
        {
            return new ChatMessageAppendResult(ChatMessageAppendOutcome.ConversationNotFound, null);
        }

        // A message of the user starts a new turn. The messages of a turn that ProPR accepted are stored in every case, so a
        // turn is never cut off by the limits.
        if (message.Role == ChatMessageRole.User && !ChatConversationLimits.AcceptsTurn(record.MessageCount, record.ContentChars))
        {
            return new ChatMessageAppendResult(ChatMessageAppendOutcome.ConversationFull, null);
        }

        var now = this.Clock.GetUtcNow();
        var contentCharacters = ChatConversationLimits.ContentCharacters(message.Content);
        var stored = new ChatMessageRecord
        {
            Id = message.Id ?? Guid.NewGuid(),
            ConversationId = record.Id,
            Sequence = record.MessageCount + 1,
            TurnId = message.TurnId,
            Role = message.Role,
            Status = message.Status,
            ContentProtected = ChatMessageContents.Protect(codec, message.Content, userId),
            ContentChars = checked((int)contentCharacters),
            CreatedAt = now,
            ConnectionId = message.Usage?.Model?.ConnectionId,
            ConfiguredModelId = message.Usage?.Model?.ConfiguredModelId,
            InputTokens = message.Usage?.InputTokens,
            OutputTokens = message.Usage?.OutputTokens,
            EstimatedCostUsd = message.Usage?.EstimatedCostUsd,
            ErrorCode = message.ErrorCode,
        };
        db.ChatMessages.Add(stored);

        record.MessageCount++;
        record.ContentChars += contentCharacters;
        record.LastMessageAt = now;
        if (message.Usage is { } usage)
        {
            record.InputTokens += usage.InputTokens;
            record.OutputTokens += usage.OutputTokens;
            if (usage.EstimatedCostUsd is { } cost)
            {
                record.EstimatedCostUsd = (record.EstimatedCostUsd ?? 0m) + cost;
            }

            if (usage.Model is { } model)
            {
                record.ConnectionId = model.ConnectionId;
                record.ConfiguredModelId = model.ConfiguredModelId;
            }
        }

        if (message.Role == ChatMessageRole.User)
        {
            record.AgentId = message.Content.Agent?.Id;
        }

        if (record.TitleProtected is null
            && message.Role == ChatMessageRole.User
            && ChatConversationLimits.TitleFromFirstMessage(message.Content.Text) is { } title)
        {
            record.TitleProtected = codec.Protect(title, ChatConversationProtection.Purpose(userId));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return new ChatMessageAppendResult(ChatMessageAppendOutcome.Appended, this.Message(stored, message.Content));
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Each batch deletes at most 500 conversations, the oldest last message first, and the messages, the turns and their
    ///     events follow through the cascading foreign keys. The retention period of the tenant is read in the statement, so a
    ///     change of the tenant setting applies at the next run. A conversation with a queued or running turn stays until the
    ///     turn ends, so the purge does not delete the conversation under a running worker.
    /// </remarks>
    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, int installationRetentionDays, CancellationToken ct = default)
    {
        var utcNow = now.ToUniversalTime();
        var deleted = 0;
        while (true)
        {
            var batch = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     DELETE FROM chat_conversations
                     WHERE id IN (
                         SELECT conversation.id
                         FROM chat_conversations AS conversation
                         JOIN tenants AS tenant ON tenant.id = conversation.tenant_id
                         WHERE conversation.last_message_at
                               < {utcNow} - make_interval(days => COALESCE(tenant.chat_retention_days, {installationRetentionDays}))
                           AND NOT EXISTS (
                               SELECT 1 FROM chat_turns AS turn
                               WHERE turn.conversation_id = conversation.id AND turn.status IN ('queued', 'running'))
                         ORDER BY conversation.last_message_at
                         LIMIT {PurgeBatchSize}
                         FOR UPDATE OF conversation SKIP LOCKED)
                     """,
                    ct)
                .ConfigureAwait(false);
            deleted += batch;
            if (batch < PurgeBatchSize)
            {
                return deleted;
            }
        }
    }

    // The conversations of the user in the client, while the user holds the role Client user or Client administrator in
    // the client. The role is stored as text, so the query names both roles.
    private IQueryable<ChatConversationRecord> Visible(Guid userId, Guid clientId) =>
        db.ChatConversations.Where(conversation =>
            conversation.UserId == userId
            && conversation.ClientId == clientId
            && db.UserClientRoles.Any(role => role.UserId == userId
                                              && role.ClientId == clientId
                                              && (role.Role == ClientRole.ClientUser || role.Role == ClientRole.ClientAdministrator)));

    // The queued and running turns. A conversation has at most one.
    private IQueryable<ChatTurnRecord> ActiveTurns() =>
        db.ChatTurns.Where(turn => turn.Status == ChatTurnStatus.Queued || turn.Status == ChatTurnStatus.Running);

    private ChatConversationSummary Summary(ChatConversationRecord record) => this.Summary(record, null);

    private ChatConversationSummary Summary(ChatConversationRecord record, ChatTurnRecord? turn) =>
        new(
            record.Id,
            record.Kind,
            record.Kind == ChatConversationKind.PullRequest
                ? new ChatPullRequest(
                    record.PullRequestProvider!.Value, record.PullRequestHostBaseUrl!, record.PullRequestRepositoryId!, record.PullRequestNumber!.Value)
                : null,
            record.TitleProtected is null ? null : this.TryUnprotect(record.TitleProtected, ChatConversationProtection.Purpose(record.UserId)),
            record.CreatedAt,
            record.LastMessageAt,
            record.MessageCount,
            record.InputTokens,
            record.OutputTokens,
            record.EstimatedCostUsd,
            record is { ConnectionId: { } connectionId, ConfiguredModelId: { } configuredModelId }
                ? new ChatModelReference(connectionId, configuredModelId)
                : null,
            turn is null ? null : new ChatActiveTurn(turn.Id, turn.Status, turn.CreatedAt, turn.StartedAt, turn.LastEventSequence),
            record.AgentId,
            ChatConversationLimits.AcceptsTurn(record.MessageCount, record.ContentChars));

    private ChatStoredMessage Message(ChatMessageRecord record, ChatMessageContent content, IReadOnlyCollection<Guid>? inReview = null) =>
        new(
            record.Id,
            record.Sequence,
            record.TurnId,
            record.Role,
            record.Status,
            content,
            record.InputTokens is null && record.OutputTokens is null && record.EstimatedCostUsd is null && record.ConfiguredModelId is null
                ? null
                : new ChatMessageUsage(
                    record is { ConnectionId: { } connectionId, ConfiguredModelId: { } configuredModelId }
                        ? new ChatModelReference(connectionId, configuredModelId)
                        : null,
                    record.InputTokens ?? 0,
                    record.OutputTokens ?? 0,
                    record.EstimatedCostUsd),
            record.ErrorCode,
            record.CreatedAt,
            record.CommentState ?? (inReview?.Contains(record.Id) == true ? ChatPreparedCommentState.InReview : ChatPreparedCommentState.Open));

    /// <summary>Reads the tool results of a conversation with the turns that wrote them, for the audit event of a turn.</summary>
    internal async Task<IReadOnlyList<(Guid? TurnId, ChatToolResult Result)>> ReadToolResultsAsync(Guid conversationId, Guid userId, CancellationToken ct)
    {
        var rows = await db.ChatMessages.AsNoTracking()
            .Where(row => row.ConversationId == conversationId && row.Role == ChatMessageRole.Tool)
            .OrderBy(row => row.Sequence)
            .Select(row => new { row.TurnId, row.ContentProtected })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var purpose = ChatConversationProtection.Purpose(userId);
        return
        [
            .. rows.Select(row => (row.TurnId, ChatMessageContents.Read(codec, row.ContentProtected, userId).ToolResult))
                .Where(entry => entry.ToolResult is not null)
                .Select(entry => (entry.TurnId, entry.ToolResult!)),
        ];
    }

    private string? TryUnprotect(string value, string purpose)
    {
        try
        {
            return codec.Unprotect(value, purpose);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    // A query returns an entity that the context already tracks with its old values, such as the conversation of an earlier
    // create, append or rename of this store. The store detaches it before it reads the conversation for a change, so the
    // read returns the values that another context may have written since.
    private void DetachTracked(Guid conversationId)
    {
        if (db.ChangeTracker.Entries<ChatConversationRecord>().FirstOrDefault(entry => entry.Entity.Id == conversationId) is { } tracked)
        {
            tracked.State = EntityState.Detached;
        }
    }
}
