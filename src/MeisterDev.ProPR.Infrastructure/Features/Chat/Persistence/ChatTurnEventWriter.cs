// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.UsageReporting.Persistence;
using MeisterDev.ProPR.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence;

/// <summary>Writes the events, the messages and the end of a running turn under the lease of its worker in PostgreSQL.</summary>
/// <remarks>
///     <para>
///         Each write of events, a message or the end locks the row of the turn under the owner, the generation and the
///         status of the lease in the same transaction, so a worker that paused past the expiry of its lease writes nothing
///         into a turn that another worker continues. The end of a turn locks the row of the conversation first, as every
///         writer of a conversation does.
///     </para>
///     <para>
///         The record of a model call locks the row of the turn by its identifier alone and writes the daily usage sample
///         in the same transaction. The usage samples are what the monthly hard caps of the client and the tenant read, as
///         for review jobs, so a chat answer counts beside the reviews and stays counted after the user deletes the
///         conversation. The turn remembers the last recorded call, so a retry of a record that was committed changes
///         nothing.
///     </para>
///     <para>
///         After the commit of a write of events or of the end, the writer notifies <see cref="ChatTurnEventSignal" />, so
///         the readers of the events endpoint on this instance read the new events at once. Without a relational database,
///         as in the tests of the API, these writes run without a transaction.
///     </para>
/// </remarks>
public sealed class ChatTurnEventWriter(
    IDbContextFactory<MeisterProPRDbContext> contexts,
    ISecretProtectionCodec codec,
    TimeProvider? time = null,
    ChatTurnEventSignal? signal = null) : IChatTurnEventWriter
{
    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<bool> StartAsync(ChatTurnClaim claim, Guid messageId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        var turn = await ChatTurnRows.LockLeasedTurnAsync(db, claim.Lease, ct).ConfigureAwait(false);
        if (turn is null)
        {
            return false;
        }

        var start = claim.IsContinuation
            ? ChatTurnEvents.Resumed(claim.CurrentMessageId, turn.ResumeCount)
            : ChatTurnEvents.Started(turn.StartedAt ?? claim.StartedAt);
        ChatTurnRows.AddEvents(db, codec, turn, [start], this.Clock.GetUtcNow());
        turn.CurrentMessageId = messageId;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        signal?.Notify(claim.TurnId);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> AppendAsync(ChatTurnLease lease, IReadOnlyList<ChatTurnEventWrite> events, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(events);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        var turn = await ChatTurnRows.LockLeasedTurnAsync(db, lease, ct).ConfigureAwait(false);
        if (turn is null)
        {
            return false;
        }

        ChatTurnRows.AddEvents(db, codec, turn, events, this.Clock.GetUtcNow());
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        signal?.Notify(lease.TurnId);
        return true;
    }

    /// <inheritdoc />
    public async Task<ChatTurnTotals?> RecordModelCallAsync(ChatTurnModelCall call, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var turn = (await db.ChatTurns
            .FromSqlInterpolated($"SELECT * FROM chat_turns WHERE id = {call.TurnId} FOR UPDATE")
            .ToListAsync(ct)
            .ConfigureAwait(false)).SingleOrDefault();
        if (turn is not null)
        {
            if (turn.LastModelCallId == call.CallId)
            {
                return ChatTurnRows.Totals(turn);
            }

            turn.ModelCalls++;
            turn.InputTokens += call.InputTokens;
            turn.OutputTokens += call.OutputTokens;
            turn.CachedInputTokens += call.CachedInputTokens;
            turn.ReasoningTokens += call.ReasoningTokens;
            turn.EstimatedCostUsd = call.CostUsd is { } cost ? (turn.EstimatedCostUsd ?? 0m) + cost : turn.EstimatedCostUsd;
            turn.CostIsApproximate |= call.CostIsApproximate || call.CostUsd is null;
            turn.LastModelCallId = call.CallId;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        // A response without usage arrives with no tokens and no cost, and an estimated call arrives with the cost of its
        // estimate. The sample of either call is approximate, so the budget does not show the spend of the day as exact.
        await new ClientTokenUsageRepository(db).UpsertAsync(
                call.ClientId,
                call.RemoteModelId,
                DateOnly.FromDateTime(this.Clock.GetUtcNow().UtcDateTime),
                call.InputTokens,
                call.OutputTokens,
                ct,
                call.CachedInputTokens,
                call.CacheWriteTokens,
                call.ReasoningTokens,
                call.CostUsd,
                call.LogicalModelName,
                await UsageSampleProviderIdentity.ReadAsync(db, call.ConnectionId, ct).ConfigureAwait(false),
                call.CostIsApproximate)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return turn is null ? null : ChatTurnRows.Totals(turn);
    }

    /// <inheritdoc />
    public async Task<bool> StoreStepAsync(ChatTurnLease lease, ChatTurnStep step, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(step);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        if (await ChatTurnRows.LockConversationAsync(db, lease.ConversationId, ct).ConfigureAwait(false) is null)
        {
            return false;
        }

        var turn = await ChatTurnRows.LockLeasedTurnAsync(db, lease, ct).ConfigureAwait(false);
        if (turn is null)
        {
            return false;
        }

        // Each append stops tracking the row of the conversation that the append before it read, and the context then stops
        // tracking the turn as a dependent row, so the change of the turn is saved before the messages.
        turn.ToolCalls += step.ToolCalls;
        turn.CurrentMessageId = step.NextMessageId;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var store = new ChatConversationStore(db, codec, this.Clock);
        var usage = new ChatMessageUsage(step.Model, step.CallUsage.InputTokens, step.CallUsage.OutputTokens, step.CallUsage.CostUsd);
        IEnumerable<ChatMessageAppend> messages =
        [
            new(turn.Id, ChatMessageRole.Assistant, ChatMessageStatus.Completed, step.Content, usage, Id: step.MessageId),
            .. step.Tools.Select(tool => new ChatMessageAppend(
                turn.Id,
                ChatMessageRole.Tool,
                ChatMessageStatus.Completed,
                new ChatMessageContent(ToolResult: tool.Result),
                Id: tool.MessageId)),
        ];
        foreach (var message in messages)
        {
            var appended = await store.AppendMessageAsync(turn.UserId, turn.ClientId, turn.ConversationId, message, ct).ConfigureAwait(false);
            if (appended.Outcome != ChatMessageAppendOutcome.Appended)
            {
                throw new InvalidOperationException($"The conversation of chat turn {turn.Id} refused a message of a step: {appended.Outcome}.");
            }
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<ChatTurnEnd?> FinishAsync(ChatTurnLease lease, ChatTurnEnd end, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(end);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        if (await ChatTurnRows.LockConversationAsync(db, lease.ConversationId, ct).ConfigureAwait(false) is null)
        {
            return null;
        }

        var turn = await ChatTurnRows.LockLeasedTurnAsync(db, lease, ct).ConfigureAwait(false);
        if (turn is null)
        {
            return null;
        }

        // The stop endpoint sets the flag under the same lock, so a stop that ProPR accepted before this point wins over
        // the answer or the failure that the worker brings.
        var written = turn.StopRequestedAt is null ? end : end.AsStopped();
        await ChatTurnRows.EndAsync(db, codec, this.Clock, turn, written, ct).ConfigureAwait(false);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        signal?.Notify(lease.TurnId);
        return written;
    }
}
