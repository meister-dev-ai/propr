// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Creates and stops the turns of the conversations, and deletes the events of ended turns.</summary>
/// <remarks>
///     Every method filters by the user and the client, so a turn of another user's conversation reads as absent. A user
///     who lost the role Client user or Client administrator in the client reaches no conversation.
/// </remarks>
public interface IChatTurnStore
{
    /// <summary>
    ///     Stores the message of the user, the turn with the status queued and the event <c>turn.queued</c> in one
    ///     transaction.
    /// </summary>
    /// <param name="turn">The turn and the message of the user.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     The ids of the turn and of the message, or the reason why ProPR stored nothing: the conversation does not exist,
    ///     it is full, or it already has a queued or running turn.
    /// </returns>
    Task<ChatTurnCreateResult> CreateAsync(ChatTurnCreate turn, CancellationToken ct = default);

    /// <summary>
    ///     Stops the active turn of a conversation. A queued turn ends as stopped at once, with an empty assistant message
    ///     and the event <c>turn.stopped</c>. A running turn gets its stop flag, which the worker that runs it reads.
    /// </summary>
    /// <param name="userId">The owner of the conversation.</param>
    /// <param name="clientId">The client of the conversation.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatTurnStopResult> StopAsync(Guid userId, Guid clientId, Guid conversationId, CancellationToken ct = default);

    /// <summary>
    ///     Returns the state of a turn and its events after a sequence, in order, with the content decrypted. The turn and its
    ///     events come from one query on the primary key of the turn and the key (turn, sequence) of the events, because a
    ///     reader on an instance that does not run the turn repeats the read every 500 milliseconds.
    /// </summary>
    /// <param name="userId">The owner of the conversation.</param>
    /// <param name="clientId">The client of the conversation.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="turnId">The turn.</param>
    /// <param name="afterSequence">The sequence after which the events start; 0 for every event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     The state and the events, or the outcome that the conversation does not exist for the user or that the turn does
    ///     not exist in the conversation.
    /// </returns>
    Task<ChatTurnEventRead> ReadEventsAsync(
        Guid userId,
        Guid clientId,
        Guid conversationId,
        Guid turnId,
        int afterSequence,
        CancellationToken ct = default);

    /// <summary>Deletes the events of every turn that ended before the cutoff.</summary>
    /// <param name="endedBefore">The cutoff.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted events.</returns>
    Task<int> PurgeEventsAsync(DateTimeOffset endedBefore, CancellationToken ct = default);
}
