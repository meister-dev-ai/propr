// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

// The status is stored as text, so a value stays readable in the database and the lease store can name it in SQL. A check
// constraint refuses a value that this build does not write.
internal sealed class ChatTurnEntityTypeConfiguration : IEntityTypeConfiguration<ChatTurnRecord>
{
    public void Configure(EntityTypeBuilder<ChatTurnRecord> builder)
    {
        builder.ToTable(
            "chat_turns",
            table => table.HasCheckConstraint("ck_chat_turns_status", "status IN ('queued', 'running', 'completed', 'stopped', 'failed')"));
        builder.HasKey(turn => turn.Id);
        builder.Property(turn => turn.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(turn => turn.ConversationId).HasColumnName("conversation_id").IsRequired();
        builder.Property(turn => turn.TenantId).HasColumnName("tenant_id").IsRequired();
        builder.Property(turn => turn.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(turn => turn.UserId).HasColumnName("user_id").IsRequired();

        // The message and the turn are written in one transaction, and each names the other, so neither has a foreign key
        // to the other. Both go with the conversation.
        builder.Property(turn => turn.UserMessageId).HasColumnName("user_message_id").IsRequired();
        builder.Property(turn => turn.Status)
            .HasColumnName("status")
            .HasMaxLength(16)
            .HasConversion(status => ChatTurnStatusText.ToStored(status), stored => ChatTurnStatusText.FromStored(stored))
            .IsRequired();
        builder.Property(turn => turn.LimitReached).HasColumnName("limit_reached").HasMaxLength(32);
        builder.Property(turn => turn.StopReason).HasColumnName("stop_reason").HasMaxLength(32);
        builder.Property(turn => turn.ErrorCode).HasColumnName("error_code").HasMaxLength(64);
        builder.Property(turn => turn.ConnectionId).HasColumnName("connection_id").IsRequired();
        builder.Property(turn => turn.ConfiguredModelId).HasColumnName("configured_model_id").IsRequired();
        builder.Property(turn => turn.ReasoningLevel).HasColumnName("reasoning_level").HasMaxLength(32);
        builder.Property(turn => turn.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(turn => turn.QueuedAt).HasColumnName("queued_at").IsRequired();
        builder.Property(turn => turn.StartedAt).HasColumnName("started_at");
        builder.Property(turn => turn.EndedAt).HasColumnName("ended_at");
        builder.Property(turn => turn.LeaseOwner).HasColumnName("lease_owner").HasMaxLength(256);
        builder.Property(turn => turn.LeaseGeneration).HasColumnName("lease_generation").IsRequired();
        builder.Property(turn => turn.LeaseExpiresAt).HasColumnName("lease_expires_at");
        builder.Property(turn => turn.ResumeCount).HasColumnName("resume_count").IsRequired();
        builder.Property(turn => turn.StopRequestedAt).HasColumnName("stop_requested_at");
        builder.Property(turn => turn.CurrentMessageId).HasColumnName("current_message_id");
        builder.Property(turn => turn.LastEventSequence).HasColumnName("last_event_sequence").IsRequired();
        builder.Property(turn => turn.ModelCalls).HasColumnName("model_calls").IsRequired();
        builder.Property(turn => turn.ToolCalls).HasColumnName("tool_calls").IsRequired();
        builder.Property(turn => turn.InputTokens).HasColumnName("input_tokens").IsRequired();
        builder.Property(turn => turn.OutputTokens).HasColumnName("output_tokens").IsRequired();
        builder.Property(turn => turn.CachedInputTokens).HasColumnName("cached_input_tokens").IsRequired();
        builder.Property(turn => turn.ReasoningTokens).HasColumnName("reasoning_tokens").IsRequired();
        builder.Property(turn => turn.EstimatedCostUsd).HasColumnName("estimated_cost_usd").HasPrecision(18, 8);
        builder.Property(turn => turn.LastModelCallId).HasColumnName("last_model_call_id");
        builder.Property(turn => turn.CostIsApproximate).HasColumnName("cost_is_approximate").HasDefaultValue(false);
        builder.Property(turn => turn.TraceParent).HasColumnName("trace_parent").HasMaxLength(64);
        builder.Property(turn => turn.DefinitionsJson).HasColumnName("definitions_json").HasColumnType("jsonb");

        builder.HasOne(turn => turn.Conversation)
            .WithMany()
            .HasForeignKey(turn => turn.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);

        // A conversation has at most one queued or running turn, because the next turn builds on the answer of the previous
        // one. The sweep reads queued turns by their queue time and running turns by the expiry of their lease, and the
        // purge of events reads ended turns by their end.
        builder.HasIndex(turn => turn.ConversationId)
            .IsUnique()
            .HasFilter("status IN ('queued', 'running')")
            .HasDatabaseName("ux_chat_turns_active_conversation");
        builder.HasIndex(turn => new { turn.ConversationId, turn.CreatedAt }).HasDatabaseName("ix_chat_turns_conversation_created_at");
        builder.HasIndex(turn => new { turn.Status, turn.LeaseExpiresAt }).HasDatabaseName("ix_chat_turns_status_lease_expires_at");
        builder.HasIndex(turn => new { turn.Status, turn.QueuedAt }).HasDatabaseName("ix_chat_turns_status_queued_at");
        builder.HasIndex(turn => turn.EndedAt).HasDatabaseName("ix_chat_turns_ended_at");
    }
}

internal sealed class ChatTurnEventEntityTypeConfiguration : IEntityTypeConfiguration<ChatTurnEventRecord>
{
    public void Configure(EntityTypeBuilder<ChatTurnEventRecord> builder)
    {
        builder.ToTable(
            "chat_turn_events",
            table => table.HasCheckConstraint(
                "ck_chat_turn_events_payload",
                "(payload_json IS NULL) <> (payload_protected IS NULL)"));
        builder.HasKey(turnEvent => new { turnEvent.TurnId, turnEvent.Sequence });
        builder.Property(turnEvent => turnEvent.TurnId).HasColumnName("turn_id");
        builder.Property(turnEvent => turnEvent.Sequence).HasColumnName("sequence").ValueGeneratedNever();
        builder.Property(turnEvent => turnEvent.Type).HasColumnName("type").HasMaxLength(32).IsRequired();
        builder.Property(turnEvent => turnEvent.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb");
        builder.Property(turnEvent => turnEvent.PayloadProtected).HasColumnName("payload_protected");
        builder.Property(turnEvent => turnEvent.CreatedAt).HasColumnName("created_at").IsRequired();

        builder.HasOne(turnEvent => turnEvent.Turn)
            .WithMany()
            .HasForeignKey(turnEvent => turnEvent.TurnId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>The text form of <see cref="ChatTurnStatus" /> in the column <c>chat_turns.status</c>.</summary>
internal static class ChatTurnStatusText
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Stopped = "stopped";
    public const string Failed = "failed";

    public static string ToStored(ChatTurnStatus status) => status switch
    {
        ChatTurnStatus.Running => Running,
        ChatTurnStatus.Completed => Completed,
        ChatTurnStatus.Stopped => Stopped,
        ChatTurnStatus.Failed => Failed,
        _ => Queued,
    };

    public static ChatTurnStatus FromStored(string stored) => stored switch
    {
        Running => ChatTurnStatus.Running,
        Completed => ChatTurnStatus.Completed,
        Stopped => ChatTurnStatus.Stopped,
        Failed => ChatTurnStatus.Failed,
        _ => ChatTurnStatus.Queued,
    };
}
