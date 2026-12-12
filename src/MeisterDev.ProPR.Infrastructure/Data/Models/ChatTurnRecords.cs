// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>One turn of a conversation: one message of the user and the work that answers it.</summary>
public sealed class ChatTurnRecord
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public ChatConversationRecord? Conversation { get; set; }

    /// <summary>The tenant, the client and the user of the conversation, for the checks at the claim.</summary>
    public Guid TenantId { get; set; }

    public Guid ClientId { get; set; }
    public Guid UserId { get; set; }

    /// <summary>The message of the user that the turn answers.</summary>
    public Guid UserMessageId { get; set; }

    public ChatTurnStatus Status { get; set; }

    /// <summary>The limit that ended the tool calls or the answer, such as <c>output</c>, or null.</summary>
    public string? LimitReached { get; set; }

    public string? StopReason { get; set; }
    public string? ErrorCode { get; set; }

    /// <summary>The chat model of the turn and its reasoning level when the turn was queued.</summary>
    public Guid ConnectionId { get; set; }

    public Guid ConfiguredModelId { get; set; }
    public string? ReasoningLevel { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the turn entered the queue: at the creation and at each requeue or hand-back.</summary>
    public DateTimeOffset QueuedAt { get; set; }

    /// <summary>When a worker first claimed the turn; the time limit of a turn counts from it.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>The worker that holds the lease, as <c>{MachineName}:{ProcessId}</c>, or null while no worker holds it.</summary>
    public string? LeaseOwner { get; set; }

    /// <summary>The generation of the last claim; every claim raises it by one.</summary>
    public long LeaseGeneration { get; set; }

    public DateTimeOffset? LeaseExpiresAt { get; set; }

    /// <summary>How often the turn lost the instance that ran it.</summary>
    public int ResumeCount { get; set; }

    public DateTimeOffset? StopRequestedAt { get; set; }

    /// <summary>The assistant message that the running model call writes.</summary>
    public Guid? CurrentMessageId { get; set; }

    /// <summary>The sequence of the newest event of the turn.</summary>
    public int LastEventSequence { get; set; }

    public int ModelCalls { get; set; }
    public int ToolCalls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }

    /// <summary>The parts of the input tokens from the prompt cache and of the output tokens for reasoning.</summary>
    public long CachedInputTokens { get; set; }

    public long ReasoningTokens { get; set; }

    /// <summary>The estimated cost in US dollars, or null while no model call of the turn had a price.</summary>
    public decimal? EstimatedCostUsd { get; set; }

    /// <summary>The model call that ProPR recorded last, so a repeated record of the same call changes nothing.</summary>
    public Guid? LastModelCallId { get; set; }

    /// <summary>Whether a recorded model call had no price, no usage or an estimated usage, so the cost is approximate.</summary>
    public bool CostIsApproximate { get; set; }

    /// <summary>The W3C trace context of the request that created the turn.</summary>
    public string? TraceParent { get; set; }

    /// <summary>The versions of the instructions, skills and the agent that the turn uses as JSON, or null for none.</summary>
    public string? DefinitionsJson { get; set; }
}

/// <summary>One event of a turn, for the live display and the replay after a reconnect.</summary>
public sealed class ChatTurnEventRecord
{
    public Guid TurnId { get; set; }
    public ChatTurnRecord? Turn { get; set; }

    /// <summary>The position of the event in the turn, from 1.</summary>
    public int Sequence { get; set; }

    public string Type { get; set; } = string.Empty;

    /// <summary>The data of an event without content as JSON, or null for an event with content.</summary>
    public string? PayloadJson { get; set; }

    /// <summary>The data of an event with content, encrypted under the purpose of the user, or null for an event without content.</summary>
    public string? PayloadProtected { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
