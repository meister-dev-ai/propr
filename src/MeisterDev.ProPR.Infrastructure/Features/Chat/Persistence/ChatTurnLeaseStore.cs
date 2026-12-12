// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence;

/// <summary>Claims, renews, hands back and requeues the leases of the workers on turns in PostgreSQL.</summary>
/// <remarks>
///     <para>
///         The store follows the pattern of the review leases: a claim is one conditional update that moves the turn from
///         queued to running, sets the owner, raises the generation and sets the expiry by the database clock, and returns
///         the facts of the claim. The inner select locks the row with <c>SKIP LOCKED</c>, so a second worker that claims
///         the same turn misses it at once.
///     </para>
///     <para>
///         Each method opens its own context, because the heartbeats of many turns renew at the same time.
///     </para>
///     <para>
///         A sweep that ends a turn notifies <see cref="ChatTurnEventSignal" /> after the commit, so a reader of the events
///         on this instance reads the final event at once. It also writes the audit event of the turn, because the worker that
///         called the model is lost and cannot write it.
///     </para>
/// </remarks>
public sealed class ChatTurnLeaseStore(
    IDbContextFactory<MeisterProPRDbContext> contexts,
    ISecretProtectionCodec codec,
    TimeProvider? time = null,
    ChatTurnEventSignal? signal = null,
    IUserAccountAuditLog? audit = null) : IChatTurnLeaseStore
{
    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<ChatTurnClaim?> TryClaimNextAsync(
        string owner,
        TimeSpan leaseDuration,
        TimeSpan minimumQueueAge,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Without a queue age, every queued turn qualifies, also one whose queue time the clock of the instance that
        // stored it set a moment ahead of the database clock. The update returns every fact of the claim, so no later read
        // can return the values of a newer claim of the same owner.
        var claimed = await db.Database.SqlQuery<ClaimRow>(
                $"""
                 UPDATE chat_turns
                 SET status = 'running',
                     lease_owner = {owner},
                     lease_generation = lease_generation + 1,
                     lease_expires_at = now() + make_interval(secs => {leaseDuration.TotalSeconds}),
                     started_at = COALESCE(started_at, now())
                 WHERE id = (
                     SELECT id FROM chat_turns
                     WHERE status = 'queued'
                       AND ({minimumQueueAge.TotalSeconds} <= 0 OR queued_at <= now() - make_interval(secs => {minimumQueueAge.TotalSeconds}))
                     ORDER BY queued_at, id
                     LIMIT 1
                     FOR UPDATE SKIP LOCKED)
                 RETURNING id AS "Id", conversation_id AS "ConversationId", lease_owner AS "LeaseOwner",
                     lease_generation AS "LeaseGeneration", lease_expires_at AS "LeaseExpiresAt", tenant_id AS "TenantId",
                     client_id AS "ClientId", user_id AS "UserId", user_message_id AS "UserMessageId",
                     connection_id AS "ConnectionId", configured_model_id AS "ConfiguredModelId",
                     reasoning_level AS "ReasoningLevel", resume_count AS "ResumeCount",
                     current_message_id AS "CurrentMessageId", stop_requested_at IS NOT NULL AS "StopRequested",
                     created_at AS "CreatedAt", started_at AS "StartedAt", model_calls AS "ModelCalls",
                     tool_calls AS "ToolCalls", input_tokens AS "InputTokens", output_tokens AS "OutputTokens",
                     estimated_cost_usd AS "EstimatedCostUsd", cost_is_approximate AS "CostIsApproximate",
                     cached_input_tokens AS "CachedInputTokens", reasoning_tokens AS "ReasoningTokens",
                     trace_parent AS "TraceParent", definitions_json::text AS "DefinitionsJson"
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return claimed.Count == 0 ? null : claimed[0].ToClaim();
    }

    /// <inheritdoc />
    public async Task<ChatTurnRenewal> TryRenewAsync(ChatTurnLease lease, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var renewed = await db.Database.SqlQuery<bool>(
                $"""
                 UPDATE chat_turns
                 SET lease_expires_at = now() + make_interval(secs => {leaseDuration.TotalSeconds})
                 WHERE id = {lease.TurnId} AND lease_owner = {lease.Owner} AND lease_generation = {lease.Generation} AND status = 'running'
                 RETURNING stop_requested_at IS NOT NULL AS "Value"
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return renewed.Count == 0 ? ChatTurnRenewal.Lost : renewed[0] ? ChatTurnRenewal.StopFlagged : ChatTurnRenewal.Kept;
    }

    /// <inheritdoc />
    public async Task<bool> TryReleaseAsync(ChatTurnLease lease, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var released = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE chat_turns
                 SET status = 'queued', lease_owner = NULL, lease_expires_at = NULL, queued_at = now()
                 WHERE id = {lease.TurnId} AND lease_owner = {lease.Owner} AND lease_generation = {lease.Generation} AND status = 'running'
                 """,
                ct)
            .ConfigureAwait(false);
        return released > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChatTurnExpiredLease>> ListExpiredAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Database.SqlQuery<ExpiredLeaseRow>(
                $"""
                 SELECT id AS "TurnId", conversation_id AS "ConversationId", lease_generation AS "Generation"
                 FROM chat_turns
                 WHERE status = 'running' AND lease_expires_at < now()
                 ORDER BY lease_expires_at
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(row => new ChatTurnExpiredLease(row.TurnId, row.ConversationId, row.Generation))];
    }

    /// <inheritdoc />
    public async Task<ChatTurnRequeueOutcome> TryRequeueExpiredAsync(
        ChatTurnExpiredLease lease,
        int maxInstanceLosses,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Two sweeps that find the same expired lease wait for each other on the row of the conversation, and the second
        // finds the turn queued or under a new generation.
        if (await ChatTurnRows.LockConversationAsync(db, lease.ConversationId, ct).ConfigureAwait(false) is null)
        {
            return ChatTurnRequeueOutcome.Unchanged;
        }

        var turn = (await db.ChatTurns
            .FromSqlInterpolated(
                $"""
                 SELECT * FROM chat_turns
                 WHERE id = {lease.TurnId} AND lease_generation = {lease.Generation} AND status = 'running' AND lease_expires_at < now()
                 FOR UPDATE
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false)).SingleOrDefault();
        if (turn is null)
        {
            return ChatTurnRequeueOutcome.Unchanged;
        }

        ChatTurnRequeueOutcome outcome;
        ChatTurnAudit? ended = null;
        if (turn.ResumeCount + 1 >= maxInstanceLosses)
        {
            // A stop that the user requested before the last loss ends the turn as stopped, as the next run would have.
            turn.ResumeCount++;
            var lost = ChatTurnEnd.Failed(
                Guid.NewGuid(),
                new ChatModelReference(turn.ConnectionId, turn.ConfiguredModelId),
                ChatCodes.InstanceLost,
                ChatCodes.InstanceLostMessage);
            var stopped = turn.StopRequestedAt is not null;
            await ChatTurnRows.EndAsync(db, codec, this.Clock, turn, stopped ? lost.AsStopped() : lost, ct).ConfigureAwait(false);
            outcome = stopped ? ChatTurnRequeueOutcome.Stopped : ChatTurnRequeueOutcome.Failed;
            ended = audit is null ? null : await ChatTurnRows.AuditAsync(db, codec, this.Clock, turn, ct).ConfigureAwait(false);
        }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     UPDATE chat_turns
                     SET status = 'queued', lease_owner = NULL, lease_expires_at = NULL, queued_at = now(), resume_count = resume_count + 1
                     WHERE id = {turn.Id}
                     """,
                    ct)
                .ConfigureAwait(false);
            outcome = ChatTurnRequeueOutcome.Requeued;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (outcome is ChatTurnRequeueOutcome.Failed or ChatTurnRequeueOutcome.Stopped)
        {
            signal?.Notify(turn.Id);
        }

        if (ended is not null)
        {
            audit!.ChatTurnCompleted(ended);
        }

        return outcome;
    }

    private sealed class ClaimRow
    {
        public Guid Id { get; set; }
        public Guid ConversationId { get; set; }
        public string LeaseOwner { get; set; } = string.Empty;
        public long LeaseGeneration { get; set; }
        public DateTimeOffset LeaseExpiresAt { get; set; }
        public Guid TenantId { get; set; }
        public Guid ClientId { get; set; }
        public Guid UserId { get; set; }
        public Guid UserMessageId { get; set; }
        public Guid ConnectionId { get; set; }
        public Guid ConfiguredModelId { get; set; }
        public string? ReasoningLevel { get; set; }
        public int ResumeCount { get; set; }
        public Guid? CurrentMessageId { get; set; }
        public bool StopRequested { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public int ModelCalls { get; set; }
        public int ToolCalls { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public decimal? EstimatedCostUsd { get; set; }
        public bool CostIsApproximate { get; set; }
        public long CachedInputTokens { get; set; }
        public long ReasoningTokens { get; set; }
        public string? TraceParent { get; set; }
        public string? DefinitionsJson { get; set; }

        public ChatTurnClaim ToClaim() =>
            new(
                new ChatTurnLease(this.Id, this.ConversationId, this.LeaseOwner, this.LeaseGeneration, this.LeaseExpiresAt),
                this.TenantId,
                this.ClientId,
                this.UserId,
                this.UserMessageId,
                new ChatModelReference(this.ConnectionId, this.ConfiguredModelId),
                this.ReasoningLevel,
                this.ResumeCount,
                this.CurrentMessageId,
                this.StopRequested,
                this.CreatedAt,
                this.StartedAt,
                new ChatTurnTotals(
                    this.ModelCalls,
                    this.ToolCalls,
                    this.InputTokens,
                    this.OutputTokens,
                    this.EstimatedCostUsd,
                    this.CostIsApproximate,
                    this.CachedInputTokens,
                    this.ReasoningTokens),
                this.TraceParent,
                AiDefinitionMapping.ToTurnDefinitions(this.DefinitionsJson));
    }

    private sealed class ExpiredLeaseRow
    {
        public Guid TurnId { get; set; }
        public Guid ConversationId { get; set; }
        public long Generation { get; set; }
    }
}
