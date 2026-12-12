// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>One conversation of a user in a client.</summary>
public sealed class ChatConversationRecord
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ClientId { get; set; }
    public Guid UserId { get; set; }
    public ChatConversationKind Kind { get; set; }

    /// <summary>The provider of the pull request of a PR chat, as the pull request list stores it; null for a general chat.</summary>
    public ScmProvider? PullRequestProvider { get; set; }

    public string? PullRequestHostBaseUrl { get; set; }
    public string? PullRequestRepositoryId { get; set; }
    public int? PullRequestNumber { get; set; }

    /// <summary>The title encrypted under the purpose of the user, or null while the conversation has no title.</summary>
    public string? TitleProtected { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When ProPR stored the last message; the creation time while the conversation has no message.</summary>
    public DateTimeOffset LastMessageAt { get; set; }

    public int MessageCount { get; set; }

    /// <summary>The characters of the content of the messages in plain text, not of their stored form.</summary>
    public long ContentChars { get; set; }

    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal? EstimatedCostUsd { get; set; }

    /// <summary>The AI connection of the last answer. No foreign key, so a deleted connection leaves the conversation in place.</summary>
    public Guid? ConnectionId { get; set; }

    /// <summary>The configured model of the last answer. No foreign key, for the same reason as the connection.</summary>
    public Guid? ConfiguredModelId { get; set; }

    /// <summary>The agent of the last message of the user, or null for the built-in agent "General". The agent can be deleted.</summary>
    public Guid? AgentId { get; set; }

    public TenantRecord? Tenant { get; set; }
    public ClientRecord? Client { get; set; }
    public AppUserRecord? User { get; set; }
    public ICollection<ChatMessageRecord> Messages { get; set; } = [];
}

/// <summary>One complete message of a conversation.</summary>
public sealed class ChatMessageRecord
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }

    /// <summary>The position of the message in the conversation, from 1.</summary>
    public int Sequence { get; set; }

    /// <summary>The turn that wrote the message, or null.</summary>
    public Guid? TurnId { get; set; }

    public ChatMessageRole Role { get; set; }
    public ChatMessageStatus Status { get; set; }

    /// <summary>The content as JSON, encrypted under the purpose of the user who owns the conversation.</summary>
    public string ContentProtected { get; set; } = string.Empty;

    /// <summary>The characters of the content in plain text, not of its stored form.</summary>
    public int ContentChars { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The AI connection of the model call that wrote an assistant message. No foreign key.</summary>
    public Guid? ConnectionId { get; set; }

    /// <summary>The configured model of the model call that wrote an assistant message. No foreign key.</summary>
    public Guid? ConfiguredModelId { get; set; }

    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public decimal? EstimatedCostUsd { get; set; }
    public string? ErrorCode { get; set; }

    /// <summary>
    ///     Whether the user posted or discarded the comment that a tool message holds, or null. A draft with the identifier of
    ///     the message shows that the comment is in the review of the user, so this column does not hold that state.
    /// </summary>
    public ChatPreparedCommentState? CommentState { get; set; }

    public ChatConversationRecord? Conversation { get; set; }
}
