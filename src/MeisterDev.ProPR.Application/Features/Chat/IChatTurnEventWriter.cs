// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Writes the events, the messages and the end of a running turn for the worker that holds its lease.</summary>
/// <remarks>
///     Every write of an event, a message or the end checks the owner, the generation and the status of the turn in the
///     same transaction and writes nothing when the worker lost the lease, the turn ended or the conversation is deleted.
///     The record of a model call is the exception, because the provider charged the call in each of these cases. The data
///     of an event with content is encrypted under the purpose of the owner of the conversation.
/// </remarks>
public interface IChatTurnEventWriter
{
    /// <summary>
    ///     Marks the start of a model call: writes <c>turn.started</c> for the first start of the turn or
    ///     <c>turn.resumed</c> for a continuation, and records the assistant message that the model call writes.
    /// </summary>
    /// <param name="claim">The claim of the worker.</param>
    /// <param name="messageId">The assistant message that the model call writes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the worker still holds the lease and the store wrote the event.</returns>
    Task<bool> StartAsync(ChatTurnClaim claim, Guid messageId, CancellationToken ct = default);

    /// <summary>Appends events to the running turn.</summary>
    /// <param name="lease">The lease of the worker.</param>
    /// <param name="events">The events in order.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the worker still holds the lease and the store wrote the events.</returns>
    Task<bool> AppendAsync(ChatTurnLease lease, IReadOnlyList<ChatTurnEventWrite> events, CancellationToken ct = default);

    /// <summary>
    ///     Records a model call that answered: adds its tokens and its cost to the totals of the turn and to the daily usage
    ///     sample of the client in one transaction.
    /// </summary>
    /// <remarks>
    ///     The record does not depend on the lease, because the provider charged the call also when the worker lost the
    ///     lease meanwhile. A turn that is deleted with its conversation still adds the call to the usage sample. A second
    ///     record of the same call, such as a retry after a commit whose answer was lost, changes nothing.
    /// </remarks>
    /// <param name="call">The model call.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The totals of the turn with the call, or null when the turn is deleted.</returns>
    Task<ChatTurnTotals?> RecordModelCallAsync(ChatTurnModelCall call, CancellationToken ct = default);

    /// <summary>
    ///     Stores a completed step of the turn in one transaction: the assistant message with its tool calls and its usage,
    ///     the tool messages with the results, the number of tool calls of the turn, and the assistant message that the next
    ///     model call writes.
    /// </summary>
    /// <param name="lease">The lease of the worker.</param>
    /// <param name="step">The completed step.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the worker still holds the lease and the store wrote the step.</returns>
    Task<bool> StoreStepAsync(ChatTurnLease lease, ChatTurnStep step, CancellationToken ct = default);

    /// <summary>
    ///     Ends the turn: stores the assistant message, adds its tokens and cost to the conversation, writes the events of
    ///     the end with the totals of the turn and sets the final status. The lease ends with the turn.
    /// </summary>
    /// <remarks>
    ///     A stop that the user requested before the end was written wins: a completed or failed end is stored as stopped,
    ///     with the text of a completed answer.
    /// </remarks>
    /// <param name="lease">The lease of the worker.</param>
    /// <param name="end">How the turn ends.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The end that the store wrote, or null when the worker does not hold the lease any more.</returns>
    Task<ChatTurnEnd?> FinishAsync(ChatTurnLease lease, ChatTurnEnd end, CancellationToken ct = default);
}
