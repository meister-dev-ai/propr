// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence;

/// <summary>The locks and the event rows that the stores of the turns share.</summary>
/// <remarks>
///     Every writer locks the row of the conversation before the row of the turn, so two writers of one conversation never
///     wait for each other in opposite order. The raw queries are executed as written, so each lock applies to the row that
///     the caller changes afterwards. Without a relational database, as in the tests of the API, the queries read the rows
///     without a lock.
///     <para>
///         The row of the conversation is read without tracking. The caller needs only the lock, and the store of the
///         conversations reads the locked row again when it appends a message. A tracked copy would be detached by that read
///         while the tracked turn still refers to it, and the changes of the turn would then not be saved.
///     </para>
/// </remarks>
internal static class ChatTurnRows
{
    /// <summary>
    ///     Locks the row of a conversation of the user in the client while the user holds the role Client user or Client
    ///     administrator in the client, or returns null when there is no such conversation or the user lost the role.
    /// </summary>
    public static async Task<ChatConversationRecord?> LockOwnConversationAsync(
        MeisterProPRDbContext db,
        Guid conversationId,
        Guid userId,
        Guid clientId,
        CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return await db.ChatConversations
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    row => row.Id == conversationId
                           && row.UserId == userId
                           && row.ClientId == clientId
                           && db.UserClientRoles.Any(role =>
                               role.UserId == userId
                               && role.ClientId == clientId
                               && (role.Role == ClientRole.ClientUser || role.Role == ClientRole.ClientAdministrator)),
                    ct)
                .ConfigureAwait(false);
        }

        return (await db.ChatConversations
            .FromSqlInterpolated(
                $"""
                 SELECT conversation.* FROM chat_conversations AS conversation
                 WHERE conversation.id = {conversationId} AND conversation.user_id = {userId} AND conversation.client_id = {clientId}
                   AND EXISTS (
                       SELECT 1 FROM user_client_roles AS role
                       WHERE role.user_id = {userId} AND role.client_id = {clientId} AND role.role IN ('ClientUser', 'ClientAdministrator'))
                 FOR UPDATE OF conversation
                 """)
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false)).SingleOrDefault();
    }

    /// <summary>Locks the row of a conversation, or returns null when the conversation is deleted.</summary>
    public static async Task<ChatConversationRecord?> LockConversationAsync(MeisterProPRDbContext db, Guid conversationId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return await db.ChatConversations.AsNoTracking().FirstOrDefaultAsync(row => row.Id == conversationId, ct).ConfigureAwait(false);
        }

        return (await db.ChatConversations
            .FromSqlInterpolated($"SELECT * FROM chat_conversations WHERE id = {conversationId} FOR UPDATE")
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false)).SingleOrDefault();
    }

    /// <summary>Locks the queued or running turn of a conversation, or returns null when the conversation has none.</summary>
    public static async Task<ChatTurnRecord?> LockActiveTurnAsync(MeisterProPRDbContext db, Guid conversationId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return await db.ChatTurns
                .FirstOrDefaultAsync(
                    turn => turn.ConversationId == conversationId && (turn.Status == ChatTurnStatus.Queued || turn.Status == ChatTurnStatus.Running),
                    ct)
                .ConfigureAwait(false);
        }

        return (await db.ChatTurns
            .FromSqlInterpolated($"SELECT * FROM chat_turns WHERE conversation_id = {conversationId} AND status IN ('queued', 'running') FOR UPDATE")
            .ToListAsync(ct)
            .ConfigureAwait(false)).SingleOrDefault();
    }

    /// <summary>
    ///     Locks the row of a running turn while the worker of the lease holds it, or returns null when another worker holds
    ///     it, the turn ended or the turn is deleted.
    /// </summary>
    public static async Task<ChatTurnRecord?> LockLeasedTurnAsync(MeisterProPRDbContext db, ChatTurnLease lease, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return await db.ChatTurns
                .FirstOrDefaultAsync(
                    turn => turn.Id == lease.TurnId
                            && turn.LeaseOwner == lease.Owner
                            && turn.LeaseGeneration == lease.Generation
                            && turn.Status == ChatTurnStatus.Running,
                    ct)
                .ConfigureAwait(false);
        }

        return (await db.ChatTurns
            .FromSqlInterpolated(
                $"""
                 SELECT * FROM chat_turns
                 WHERE id = {lease.TurnId} AND lease_owner = {lease.Owner} AND lease_generation = {lease.Generation} AND status = 'running'
                 FOR UPDATE
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false)).SingleOrDefault();
    }

    /// <summary>Returns the totals of the stored turn.</summary>
    public static ChatTurnTotals Totals(ChatTurnRecord turn) =>
        new(
            turn.ModelCalls,
            turn.ToolCalls,
            turn.InputTokens,
            turn.OutputTokens,
            turn.EstimatedCostUsd,
            turn.CostIsApproximate,
            turn.CachedInputTokens,
            turn.ReasoningTokens);

    /// <summary>
    ///     Adds events to a turn after its newest event. The data of an event with content is encrypted under the purpose of
    ///     the owner of the conversation, and the data of the other events stays readable JSON.
    /// </summary>
    public static void AddEvents(
        MeisterProPRDbContext db,
        ISecretProtectionCodec codec,
        ChatTurnRecord turn,
        IEnumerable<ChatTurnEventWrite> events,
        DateTimeOffset now)
    {
        var purpose = ChatConversationProtection.Purpose(turn.UserId);
        foreach (var write in events)
        {
            turn.LastEventSequence++;
            db.ChatTurnEvents.Add(
                new ChatTurnEventRecord
                {
                    TurnId = turn.Id,
                    Sequence = turn.LastEventSequence,
                    Type = write.Type,
                    PayloadJson = write.HasContent ? null : write.Data,
                    PayloadProtected = write.HasContent ? codec.Protect(write.Data, purpose) : null,
                    CreatedAt = now,
                });
        }
    }

    /// <summary>Returns the record of an ended turn for the audit log.</summary>
    public static async Task<ChatTurnAudit> AuditAsync(
        MeisterProPRDbContext db,
        ISecretProtectionCodec codec,
        TimeProvider time,
        ChatTurnRecord turn,
        CancellationToken ct)
    {
        var results = await new ChatConversationStore(db, codec, time).ReadToolResultsAsync(turn.ConversationId, turn.UserId, ct).ConfigureAwait(false);
        return new ChatTurnAudit(
            turn.UserId,
            turn.ClientId,
            turn.ConversationId,
            turn.Id,
            new ChatModelReference(turn.ConnectionId, turn.ConfiguredModelId),
            ChatTelemetry.Name(turn.Status),
            Totals(turn),
            ChatTurnAudit.CountRefused(turn.Id, results),
            ChatTurnAudit.RepositoriesOf(results),
            AiDefinitionMapping.ToTurnDefinitions(turn.DefinitionsJson));
    }

    /// <summary>
    ///     Stores the assistant message of the end of a turn, adds the events of the end with the totals of the turn and sets
    ///     the final state of the turn. The caller holds the locks of the conversation and the turn.
    /// </summary>
    /// <remarks>
    ///     The totals stay as the records of the model calls left them, because each model call adds its tokens and cost to
    ///     the turn when it answers.
    /// </remarks>
    public static async Task EndAsync(
        MeisterProPRDbContext db,
        ISecretProtectionCodec codec,
        TimeProvider time,
        ChatTurnRecord turn,
        ChatTurnEnd end,
        CancellationToken ct)
    {
        var usage = end.CallUsage is { } call
            ? new ChatMessageUsage(end.Model, call.InputTokens, call.OutputTokens, call.CostUsd)
            : null;
        var status = end.Status switch
        {
            ChatTurnStatus.Stopped => ChatMessageStatus.Stopped,
            ChatTurnStatus.Failed => ChatMessageStatus.Failed,
            _ => ChatMessageStatus.Completed,
        };
        var appended = await new ChatConversationStore(db, codec, time)
            .AppendMessageAsync(
                turn.UserId,
                turn.ClientId,
                turn.ConversationId,
                new ChatMessageAppend(
                    turn.Id,
                    ChatMessageRole.Assistant,
                    status,
                    new ChatMessageContent(end.Text.Length == 0 ? null : end.Text),
                    usage,
                    end.ErrorCode,
                    end.MessageId),
                ct)
            .ConfigureAwait(false);
        if (appended.Outcome != ChatMessageAppendOutcome.Appended)
        {
            throw new InvalidOperationException($"The conversation of chat turn {turn.Id} refused the assistant message: {appended.Outcome}.");
        }

        var now = time.GetUtcNow();
        AddEvents(db, codec, turn, ChatTurnEvents.ForEnd(end, Totals(turn)), now);
        turn.Status = end.Status;
        turn.EndedAt = now;
        turn.LimitReached = end.Limit;
        turn.StopReason = end.StopReason;
        turn.ErrorCode = end.ErrorCode;
        turn.LeaseOwner = null;
        turn.LeaseExpiresAt = null;
        turn.CurrentMessageId = null;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
