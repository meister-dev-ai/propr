// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

// The kind, the role and the status are stored as text, so a value stays readable in the database and a new value does
// not renumber the stored rows. A check constraint refuses a value that this build does not write.
internal sealed class ChatConversationEntityTypeConfiguration : IEntityTypeConfiguration<ChatConversationRecord>
{
    public void Configure(EntityTypeBuilder<ChatConversationRecord> builder)
    {
        builder.ToTable(
            "chat_conversations",
            table =>
            {
                table.HasCheckConstraint("ck_chat_conversations_kind", "kind IN ('general', 'pull_request')");
                table.HasCheckConstraint(
                    "ck_chat_conversations_pull_request",
                    "(kind = 'general' AND pull_request_provider IS NULL AND pull_request_host_base_url IS NULL"
                    + " AND pull_request_repository_id IS NULL AND pull_request_number IS NULL)"
                    + " OR (kind = 'pull_request' AND pull_request_provider IS NOT NULL AND pull_request_host_base_url IS NOT NULL"
                    + " AND pull_request_repository_id IS NOT NULL AND pull_request_number IS NOT NULL)");
            });
        builder.HasKey(conversation => conversation.Id);
        builder.Property(conversation => conversation.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(conversation => conversation.TenantId).HasColumnName("tenant_id").IsRequired();
        builder.Property(conversation => conversation.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(conversation => conversation.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(conversation => conversation.Kind)
            .HasColumnName("kind")
            .HasMaxLength(16)
            .HasConversion(
                kind => kind == ChatConversationKind.PullRequest ? "pull_request" : "general",
                stored => stored == "pull_request" ? ChatConversationKind.PullRequest : ChatConversationKind.General)
            .IsRequired();

        // The identity of the pull request is metadata, with the lengths of the pull request index sources it comes from.
        builder.Property(conversation => conversation.PullRequestProvider).HasColumnName("pull_request_provider").HasConversion<int>();
        builder.Property(conversation => conversation.PullRequestHostBaseUrl).HasColumnName("pull_request_host_base_url").HasMaxLength(512);
        builder.Property(conversation => conversation.PullRequestRepositoryId).HasColumnName("pull_request_repository_id").HasMaxLength(256);
        builder.Property(conversation => conversation.PullRequestNumber).HasColumnName("pull_request_number");

        builder.Property(conversation => conversation.TitleProtected).HasColumnName("title_protected");
        builder.Property(conversation => conversation.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(conversation => conversation.LastMessageAt).HasColumnName("last_message_at").IsRequired();
        builder.Property(conversation => conversation.MessageCount).HasColumnName("message_count").IsRequired();
        builder.Property(conversation => conversation.ContentChars).HasColumnName("content_chars").IsRequired();
        builder.Property(conversation => conversation.InputTokens).HasColumnName("input_tokens").IsRequired();
        builder.Property(conversation => conversation.OutputTokens).HasColumnName("output_tokens").IsRequired();

        // Null means that no model call of the conversation had a price, and zero would claim that the calls were free. The
        // eight decimals of the stored review usage keep the cost of a small model call from rounding to zero.
        builder.Property(conversation => conversation.EstimatedCostUsd).HasColumnName("estimated_cost_usd").HasPrecision(18, 8);
        builder.Property(conversation => conversation.ConnectionId).HasColumnName("connection_id");
        builder.Property(conversation => conversation.ConfiguredModelId).HasColumnName("configured_model_id");
        builder.Property(conversation => conversation.AgentId).HasColumnName("agent_id");

        // A conversation is personal data of its user in the client, so it goes with the user, the client and the tenant.
        builder.HasOne(conversation => conversation.Tenant)
            .WithMany()
            .HasForeignKey(conversation => conversation.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(conversation => conversation.Client)
            .WithMany()
            .HasForeignKey(conversation => conversation.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(conversation => conversation.User)
            .WithMany()
            .HasForeignKey(conversation => conversation.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // The list reads the conversations of a user in a client by their last message and their identifier, and the purge
        // reads them by the last message alone.
        builder.HasIndex(conversation => new { conversation.UserId, conversation.ClientId, conversation.LastMessageAt, conversation.Id })
            .HasDatabaseName("ix_chat_conversations_user_client_last_message");
        builder.HasIndex(conversation => conversation.LastMessageAt).HasDatabaseName("ix_chat_conversations_last_message_at");
        builder.HasIndex(conversation => conversation.TenantId).HasDatabaseName("ix_chat_conversations_tenant_id");
        builder.HasIndex(conversation => conversation.ClientId).HasDatabaseName("ix_chat_conversations_client_id");
    }
}

internal sealed class ChatMessageEntityTypeConfiguration : IEntityTypeConfiguration<ChatMessageRecord>
{
    public void Configure(EntityTypeBuilder<ChatMessageRecord> builder)
    {
        builder.ToTable(
            "chat_messages",
            table =>
            {
                table.HasCheckConstraint("ck_chat_messages_role", "role IN ('user', 'assistant', 'tool')");
                table.HasCheckConstraint("ck_chat_messages_status", "status IN ('completed', 'stopped', 'failed')");
                table.HasCheckConstraint("ck_chat_messages_comment_state", "comment_state IN ('posted', 'discarded')");
            });
        builder.HasKey(message => message.Id);
        builder.Property(message => message.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(message => message.ConversationId).HasColumnName("conversation_id").IsRequired();
        builder.Property(message => message.Sequence).HasColumnName("sequence").IsRequired();

        // The turns are stored in a table of their own, and the message keeps the identifier of its turn.
        builder.Property(message => message.TurnId).HasColumnName("turn_id");
        builder.Property(message => message.Role)
            .HasColumnName("role")
            .HasMaxLength(16)
            .HasConversion(role => ToStoredRole(role), stored => FromStoredRole(stored))
            .IsRequired();
        builder.Property(message => message.Status)
            .HasColumnName("status")
            .HasMaxLength(16)
            .HasConversion(status => ToStoredStatus(status), stored => FromStoredStatus(stored))
            .IsRequired();
        builder.Property(message => message.ContentProtected).HasColumnName("content_protected").IsRequired();
        builder.Property(message => message.ContentChars).HasColumnName("content_chars").IsRequired();
        builder.Property(message => message.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(message => message.ConnectionId).HasColumnName("connection_id");
        builder.Property(message => message.ConfiguredModelId).HasColumnName("configured_model_id");
        builder.Property(message => message.InputTokens).HasColumnName("input_tokens");
        builder.Property(message => message.OutputTokens).HasColumnName("output_tokens");
        builder.Property(message => message.EstimatedCostUsd).HasColumnName("estimated_cost_usd").HasPrecision(18, 8);
        builder.Property(message => message.ErrorCode).HasColumnName("error_code").HasMaxLength(64);
        builder.Property(message => message.CommentState)
            .HasColumnName("comment_state")
            .HasMaxLength(16)
            .HasConversion(
                decision => decision == ChatPreparedCommentState.Posted ? "posted" : "discarded",
                stored => stored == "posted" ? ChatPreparedCommentState.Posted : ChatPreparedCommentState.Discarded);

        builder.HasOne(message => message.Conversation)
            .WithMany(conversation => conversation.Messages)
            .HasForeignKey(message => message.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(message => new { message.ConversationId, message.Sequence })
            .IsUnique()
            .HasDatabaseName("ux_chat_messages_conversation_sequence");
    }

    private static string ToStoredRole(ChatMessageRole role) => role switch
    {
        ChatMessageRole.Assistant => "assistant",
        ChatMessageRole.Tool => "tool",
        _ => "user",
    };

    private static ChatMessageRole FromStoredRole(string stored) => stored switch
    {
        "assistant" => ChatMessageRole.Assistant,
        "tool" => ChatMessageRole.Tool,
        _ => ChatMessageRole.User,
    };

    private static string ToStoredStatus(ChatMessageStatus status) => status switch
    {
        ChatMessageStatus.Stopped => "stopped",
        ChatMessageStatus.Failed => "failed",
        _ => "completed",
    };

    private static ChatMessageStatus FromStoredStatus(string stored) => stored switch
    {
        "stopped" => ChatMessageStatus.Stopped,
        "failed" => ChatMessageStatus.Failed,
        _ => ChatMessageStatus.Completed,
    };
}
