// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Security.Cryptography;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Keeps the turns of the conversations and their events in PostgreSQL.</summary>
/// <remarks>
///     The creation and the stop of a turn lock the row of the conversation first, so two messages of one conversation or a
///     message and a stop do not overlap. The lock reads the conversation only while its owner holds the role Client user or
///     Client administrator in the client, so a user who lost the role after the check of the request creates and stops no
///     turn. The partial unique index on the active turn of a conversation refuses a second queued or running turn as well.
/// </remarks>
public sealed class ChatTurnStore(
    MeisterProPRDbContext db,
    ISecretProtectionCodec codec,
    TimeProvider? time = null,
    ChatTurnEventSignal? signal = null) : IChatTurnStore
{
    private const string ActiveTurnIndex = "ux_chat_turns_active_conversation";
    private const int PurgeBatchSize = 500;

    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<ChatTurnCreateResult> CreateAsync(ChatTurnCreate turn, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(turn);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        var conversation = await ChatTurnRows.LockOwnConversationAsync(db, turn.ConversationId, turn.UserId, turn.ClientId, ct).ConfigureAwait(false);
        if (conversation is null)
        {
            return new ChatTurnCreateResult(ChatTurnCreateOutcome.ConversationNotFound);
        }

        if (await ChatTurnRows.LockActiveTurnAsync(db, turn.ConversationId, ct).ConfigureAwait(false) is not null)
        {
            return new ChatTurnCreateResult(ChatTurnCreateOutcome.TurnRunning);
        }

        var turnId = turn.TurnId;
        var appended = await new ChatConversationStore(db, codec, this.Clock)
            .AppendMessageAsync(
                turn.UserId,
                turn.ClientId,
                turn.ConversationId,
                new ChatMessageAppend(
                    turnId,
                    ChatMessageRole.User,
                    ChatMessageStatus.Completed,
                    new ChatMessageContent(
                        turn.Text,
                        turn.ViewContext,
                        Agent: Shown(turn.Selection?.Definitions.Agent, turn.Selection?.AgentName),
                        Skill: Shown(turn.Selection?.Definitions.Skill, turn.Selection?.SkillName))),
                ct)
            .ConfigureAwait(false);
        switch (appended.Outcome)
        {
            case ChatMessageAppendOutcome.ConversationFull:
                return new ChatTurnCreateResult(ChatTurnCreateOutcome.ConversationFull);
            case ChatMessageAppendOutcome.ConversationNotFound:
                return new ChatTurnCreateResult(ChatTurnCreateOutcome.ConversationNotFound);
        }

        var userMessageId = appended.Message!.Id;
        var now = this.Clock.GetUtcNow();
        var record = new ChatTurnRecord
        {
            Id = turnId,
            ConversationId = turn.ConversationId,
            TenantId = turn.TenantId,
            ClientId = turn.ClientId,
            UserId = turn.UserId,
            UserMessageId = userMessageId,
            Status = ChatTurnStatus.Queued,
            ConnectionId = turn.Model.ConnectionId,
            ConfiguredModelId = turn.Model.ConfiguredModelId,
            ReasoningLevel = turn.ReasoningLevel,
            CreatedAt = now,
            QueuedAt = now,
            TraceParent = turn.TraceParent,
            DefinitionsJson = AiDefinitionMapping.ToStored(turn.Selection?.Definitions),
        };
        db.ChatTurns.Add(record);
        ChatTurnRows.AddEvents(
            db,
            codec,
            record,
            [ChatTurnEvents.Queued(turnId, turn.ConversationId, userMessageId, turn.Model.ConfiguredModelId, turn.ModelName)],
            now);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                                           {
                                               SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ActiveTurnIndex
                                           })
        {
            return new ChatTurnCreateResult(ChatTurnCreateOutcome.TurnRunning);
        }

        if (transaction is not null)
        {
            // The sweep compares the queue time with the clock of the database, as the hand-back and the requeue set it, so
            // a clock of this instance that runs ahead does not delay the claim of the turn by another instance.
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE chat_turns SET queued_at = now() WHERE id = {turnId}", ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return new ChatTurnCreateResult(ChatTurnCreateOutcome.Created, turnId, userMessageId);
    }

    private static ChatMessageDefinition? Shown(AiDefinitionVersionReference? reference, string? name) =>
        reference is null ? null : new ChatMessageDefinition(reference.Id, reference.Version, name ?? string.Empty);

    /// <inheritdoc />
    public async Task<ChatTurnStopResult> StopAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default)
    {
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        var conversation = await ChatTurnRows.LockOwnConversationAsync(db, conversationId, userId, clientId, ct).ConfigureAwait(false);
        if (conversation is null)
        {
            return new ChatTurnStopResult(ChatTurnStopOutcome.ConversationNotFound);
        }

        var turn = await ChatTurnRows.LockActiveTurnAsync(db, conversationId, ct).ConfigureAwait(false);
        if (turn is null)
        {
            return new ChatTurnStopResult(ChatTurnStopOutcome.NoActiveTurn);
        }

        var now = this.Clock.GetUtcNow();
        turn.StopRequestedAt ??= now;
        ChatTurnStopOutcome outcome;
        ChatTurnAudit? ended = null;
        if (turn.Status == ChatTurnStatus.Queued)
        {
            // No worker holds a queued turn, so the stop ends it here, without a model call.
            await ChatTurnRows.EndAsync(
                    db,
                    codec,
                    this.Clock,
                    turn,
                    ChatTurnEnd.Stopped(
                        Guid.NewGuid(),
                        string.Empty,
                        new ChatModelReference(turn.ConnectionId, turn.ConfiguredModelId),
                        ChatTurnStopReasons.User),
                    ct)
                .ConfigureAwait(false);
            outcome = ChatTurnStopOutcome.Stopped;
            ended = await ChatTurnRows.AuditAsync(db, codec, this.Clock, turn, ct).ConfigureAwait(false);
        }
        else
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            outcome = ChatTurnStopOutcome.StopRequested;
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        // The stop of a queued turn wrote the event turn.stopped, which a reader on this instance reads at once.
        if (outcome == ChatTurnStopOutcome.Stopped)
        {
            signal?.Notify(turn.Id);
        }

        return new ChatTurnStopResult(outcome, turn.Id, ended);
    }

    /// <inheritdoc />
    public async Task<ChatTurnEventRead> ReadEventsAsync(
        Guid userId,
        Guid clientId,
        Guid conversationId,
        Guid turnId,
        int afterSequence,
        CancellationToken ct = default)
    {
        // The turn carries the user and the client of its conversation, so the filter needs no join with the conversation.
        // The events come with the turn in the same query.
        var found = await db.ChatTurns.AsNoTracking()
            .Where(turn => turn.Id == turnId
                           && turn.ConversationId == conversationId
                           && turn.UserId == userId
                           && turn.ClientId == clientId
                           && db.UserClientRoles.Any(role =>
                               role.UserId == userId
                               && role.ClientId == clientId
                               && (role.Role == ClientRole.ClientUser || role.Role == ClientRole.ClientAdministrator)))
            .Select(turn => new
            {
                turn.Status,
                turn.LeaseGeneration,
                turn.LastEventSequence,
                turn.EndedAt,
                turn.LimitReached,
                turn.StopReason,
                turn.ErrorCode,
                Events = db.ChatTurnEvents
                    .Where(turnEvent => turnEvent.TurnId == turn.Id && turnEvent.Sequence > afterSequence)
                    .OrderBy(turnEvent => turnEvent.Sequence)
                    .ToList(),
            })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (found is null)
        {
            var conversationVisible = await db.ChatConversations.AsNoTracking()
                .AnyAsync(
                    conversation => conversation.Id == conversationId
                                    && conversation.UserId == userId
                                    && conversation.ClientId == clientId
                                    && db.UserClientRoles.Any(role =>
                                        role.UserId == userId
                                        && role.ClientId == clientId
                                        && (role.Role == ClientRole.ClientUser || role.Role == ClientRole.ClientAdministrator)),
                    ct)
                .ConfigureAwait(false);
            return conversationVisible ? ChatTurnEventRead.TurnNotFound : ChatTurnEventRead.ConversationNotFound;
        }

        var purpose = ChatConversationProtection.Purpose(userId);
        var events = found.Events.Select(row => new ChatTurnEvent(row.Sequence, row.Type, this.Data(row, purpose), row.CreatedAt)).ToList();
        var ended = found.Status is ChatTurnStatus.Completed or ChatTurnStatus.Stopped or ChatTurnStatus.Failed;

        // The id of the answer is read only when the purge deleted the final event that the reader still needs, because
        // the feed then builds the final event from the row of the turn.
        Guid? answerMessageId = null;
        if (ended && events.Count == 0 && found.LastEventSequence > afterSequence)
        {
            answerMessageId = await db.ChatMessages.AsNoTracking()
                .Where(message => message.ConversationId == conversationId
                                  && message.TurnId == turnId
                                  && message.Role == ChatMessageRole.Assistant)
                .OrderByDescending(message => message.Sequence)
                .Select(message => (Guid?)message.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        var snapshot = new ChatTurnSnapshot(
            turnId,
            found.Status,
            found.LeaseGeneration,
            found.LastEventSequence,
            found.EndedAt,
            found.LimitReached,
            found.StopReason,
            found.ErrorCode,
            answerMessageId);
        return new ChatTurnEventRead(ChatTurnEventReadOutcome.Found, snapshot, events);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Each batch deletes the events of at most 500 ended turns. The stored messages hold the result of an ended turn, so
    ///     a browser that reconnects after the purge reads the conversation.
    /// </remarks>
    public async Task<int> PurgeEventsAsync(DateTimeOffset endedBefore, CancellationToken ct = default)
    {
        var cutoff = endedBefore.ToUniversalTime();
        var deleted = 0;
        while (true)
        {
            var turns = await db.ChatTurns.AsNoTracking()
                .Where(turn => turn.EndedAt < cutoff
                               && turn.Status != ChatTurnStatus.Queued
                               && turn.Status != ChatTurnStatus.Running
                               && db.ChatTurnEvents.Any(turnEvent => turnEvent.TurnId == turn.Id))
                .OrderBy(turn => turn.EndedAt)
                .Select(turn => turn.Id)
                .Take(PurgeBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (turns.Count == 0)
            {
                return deleted;
            }

            deleted += await db.ChatTurnEvents.Where(turnEvent => turns.Contains(turnEvent.TurnId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            if (turns.Count < PurgeBatchSize)
            {
                return deleted;
            }
        }
    }

    // The data of an event with content that the key ring cannot decrypt any more reads as an empty object, so the
    // replay keeps the order of the events.
    private string Data(ChatTurnEventRecord row, string purpose)
    {
        if (row.PayloadJson is { } json)
        {
            return json;
        }

        try
        {
            return codec.Unprotect(row.PayloadProtected!, purpose);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "{}";
        }
    }
}
