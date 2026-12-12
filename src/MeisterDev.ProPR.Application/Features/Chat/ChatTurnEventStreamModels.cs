// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The state of a turn for a reader of its events.</summary>
/// <param name="Id">The turn.</param>
/// <param name="Status">The status of the turn.</param>
/// <param name="LeaseGeneration">The generation of the newest lease on the turn, which each claim raises.</param>
/// <param name="LastEventSequence">The sequence of the newest event. For an ended turn, it is the sequence of the final event.</param>
/// <param name="EndedAt">When the turn ended, or null while it is queued or running.</param>
/// <param name="Limit">The limit that ended the answer, such as <c>output</c>, or null.</param>
/// <param name="StopReason">Why the turn stopped, such as <c>user</c>, or null.</param>
/// <param name="ErrorCode">The code of the failure, or null.</param>
/// <param name="AnswerMessageId">
///     The assistant message that ended the turn. The store reads it only for an ended turn whose events after the requested
///     sequence are deleted, because ProPR then builds the final event from the row of the turn; otherwise null.
/// </param>
public sealed record ChatTurnSnapshot(
    Guid Id,
    ChatTurnStatus Status,
    long LeaseGeneration,
    int LastEventSequence,
    DateTimeOffset? EndedAt,
    string? Limit,
    string? StopReason,
    string? ErrorCode,
    Guid? AnswerMessageId)
{
    /// <summary>Whether the turn ended as completed, stopped or failed.</summary>
    public bool HasEnded => this.Status is ChatTurnStatus.Completed or ChatTurnStatus.Stopped or ChatTurnStatus.Failed;
}

/// <summary>What a read of the events of a turn found.</summary>
public enum ChatTurnEventReadOutcome
{
    /// <summary>The turn exists in a conversation of the user.</summary>
    Found = 0,

    /// <summary>The conversation does not exist, belongs to another user, or the user lost the role in the client.</summary>
    ConversationNotFound = 1,

    /// <summary>The conversation of the user exists, and the turn does not exist in it.</summary>
    TurnNotFound = 2,
}

/// <summary>The state of a turn and its events after a sequence, as one read of the store returns them.</summary>
/// <param name="Outcome">What the read found.</param>
/// <param name="Turn">The state of the turn, or null when the read did not find it.</param>
/// <param name="Events">The events after the requested sequence, in order, with the content decrypted.</param>
public sealed record ChatTurnEventRead(ChatTurnEventReadOutcome Outcome, ChatTurnSnapshot? Turn, IReadOnlyList<ChatTurnEvent> Events)
{
    /// <summary>The read of a conversation that does not exist for the user.</summary>
    public static ChatTurnEventRead ConversationNotFound { get; } = new(ChatTurnEventReadOutcome.ConversationNotFound, null, []);

    /// <summary>The read of a turn that does not exist in the conversation.</summary>
    public static ChatTurnEventRead TurnNotFound { get; } = new(ChatTurnEventReadOutcome.TurnNotFound, null, []);
}

/// <summary>The stored events of a turn after a sequence, for a client that reads the events without a stream.</summary>
/// <param name="Events">The events in order.</param>
/// <param name="Ended">Whether the turn ended, so no further event follows.</param>
public sealed record ChatTurnEventPage(IReadOnlyList<ChatTurnEventItem> Events, bool Ended);

/// <summary>An event of a turn.</summary>
/// <param name="Sequence">The position of the event in the turn, from 1. The stream sends it as the <c>id</c> of the event.</param>
/// <param name="Type">The type of the event, such as <c>text.delta</c> or <c>turn.completed</c>.</param>
/// <param name="Data">The data of the event, an object whose fields depend on the type.</param>
/// <param name="CreatedAt">When ProPR stored the event.</param>
public sealed record ChatTurnEventItem(int Sequence, string Type, JsonElement Data, DateTimeOffset CreatedAt)
{
    /// <summary>Returns the item of a stored event.</summary>
    /// <param name="stored">The stored event with its data as JSON.</param>
    public static ChatTurnEventItem From(ChatTurnEvent stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        using var data = JsonDocument.Parse(stored.Data);
        return new ChatTurnEventItem(stored.Sequence, stored.Type, data.RootElement.Clone(), stored.CreatedAt);
    }
}

/// <summary>An item of the event stream of a turn: an event, or a keep-alive without an event.</summary>
/// <param name="Event">The event, or null for a keep-alive.</param>
public readonly record struct ChatTurnStreamItem(ChatTurnEvent? Event)
{
    /// <summary>The keep-alive, which the stream sends after <see cref="ChatTurnEventFeed.KeepAliveInterval" /> without an event.</summary>
    public static ChatTurnStreamItem KeepAlive => default;

    /// <summary>Whether the item is a keep-alive.</summary>
    public bool IsKeepAlive => this.Event is null;
}
