// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Runtime.CompilerServices;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Reads the events of a turn for the events endpoint, once or as a stream that follows the turn until its end.</summary>
/// <remarks>
///     <para>
///         The events are rows in the database, so every instance serves them. On the instance that runs the turn, the
///         stream waits for <see cref="ChatTurnEventSignal" />, which the writer of the worker notifies after each write. On
///         any other instance, the stream reads the new events every <see cref="PollInterval" /> with one query. After
///         <see cref="KeepAliveInterval" /> without an event, the stream returns a keep-alive, so that a proxy with an idle
///         timeout keeps the connection open.
///     </para>
///     <para>
///         The stream ends after the final event of the turn. When the purge deleted the events of an ended turn, the feed
///         returns one final event built from the row of the turn, with the sequence of the deleted final event.
///     </para>
/// </remarks>
public sealed class ChatTurnEventFeed(
    IChatTurnStore turns,
    ChatTurnEventSignal signal,
    ChatTurnCancellationRegistry running,
    TimeProvider? time = null,
    ChatTelemetry? telemetry = null)
{
    /// <summary>How often a stream on an instance that does not run the turn reads new events.</summary>
    public static TimeSpan PollInterval { get; } = TimeSpan.FromMilliseconds(500);

    /// <summary>After how long without an event a stream returns a keep-alive.</summary>
    public static TimeSpan KeepAliveInterval { get; } = TimeSpan.FromSeconds(15);

    private static readonly ChatRefusal ConversationNotFound = new(
        ChatRefusalKind.NotFound,
        ChatCodes.ConversationNotFound,
        ChatCodes.ConversationNotFoundMessage);

    private static readonly ChatRefusal TurnNotFound = new(ChatRefusalKind.NotFound, ChatCodes.TurnNotFound, ChatCodes.TurnNotFoundMessage);

    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <summary>Returns the stored events of a turn after a sequence without waiting for further events.</summary>
    /// <param name="grant">The grant of <see cref="ChatConversationService.AuthorizeAsync" />.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="turnId">The turn.</param>
    /// <param name="afterSequence">The sequence of the last event that the caller received; 0 for every event.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatConversationResult<ChatTurnEventPage>> ReadAsync(
        ChatConversationGrant grant,
        Guid conversationId,
        Guid turnId,
        int afterSequence,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var read = await turns.ReadEventsAsync(grant.UserId, grant.ClientId, conversationId, turnId, afterSequence, ct).ConfigureAwait(false);
        if (Refusal(read) is { } refusal)
        {
            return ChatConversationResult<ChatTurnEventPage>.Refused(refusal);
        }

        var events = Deliverable(read, afterSequence).Select(ChatTurnEventItem.From).ToList();
        return ChatConversationResult<ChatTurnEventPage>.Done(new ChatTurnEventPage(events, read.Turn!.HasEnded));
    }

    /// <summary>
    ///     Opens the event stream of a turn after a sequence. The caller checks the result before it starts the answer, so a
    ///     turn that the caller cannot read answers with a refusal and not with an empty stream.
    /// </summary>
    /// <param name="grant">The grant of <see cref="ChatConversationService.AuthorizeAsync" />.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="turnId">The turn.</param>
    /// <param name="afterSequence">The sequence of the last event that the caller received; 0 for every event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stream, which the caller disposes, or the refusal.</returns>
    public async Task<ChatConversationResult<ChatTurnEventStream>> OpenAsync(
        ChatConversationGrant grant,
        Guid conversationId,
        Guid turnId,
        int afterSequence,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);

        // The subscription comes before the first read, so an event that the worker of this instance writes between the
        // read and the first wait wakes the stream.
        var subscription = signal.Subscribe(turnId);
        try
        {
            var changed = subscription.Changed;
            var read = await turns.ReadEventsAsync(grant.UserId, grant.ClientId, conversationId, turnId, afterSequence, ct).ConfigureAwait(false);
            if (Refusal(read) is { } refusal)
            {
                subscription.Dispose();
                return ChatConversationResult<ChatTurnEventStream>.Refused(refusal);
            }

            var reader = new ChatTurnEventReader(grant.UserId, grant.ClientId, conversationId, turnId);
            var open = telemetry?.StreamOpened(running.IsRunning(turnId, read.Turn!.LeaseGeneration));
            return ChatConversationResult<ChatTurnEventStream>.Done(new ChatTurnEventStream(this, subscription, reader, afterSequence, read, changed, open));
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Returns the events of a read that the reader has not received: the events after the sequence, or, for an ended
    ///     turn whose events the purge deleted, one final event built from the row of the turn.
    /// </summary>
    internal static IReadOnlyList<ChatTurnEvent> Deliverable(ChatTurnEventRead read, int afterSequence)
    {
        var turn = read.Turn!;
        return read.Events.Count == 0 && turn.HasEnded && turn.LastEventSequence > afterSequence
            ? [ChatTurnEvents.FinalFromTurn(turn)]
            : read.Events;
    }

    internal Task<ChatTurnEventRead> ReadEventsAsync(ChatTurnEventReader reader, int afterSequence, CancellationToken ct) =>
        turns.ReadEventsAsync(reader.UserId, reader.ClientId, reader.ConversationId, reader.TurnId, afterSequence, ct);

    // The instance that runs the turn wakes the stream through the signal, so the stream waits there until the keep-alive
    // is due. Every other instance reads again after the poll interval, also one whose run of an older lease generation
    // has not ended yet.
    internal TimeSpan WaitBeforeNextRead(ChatTurnSnapshot turn, DateTimeOffset keepAliveAt)
    {
        var now = this.Clock.GetUtcNow();
        var untilKeepAlive = keepAliveAt - now;
        return running.IsRunning(turn.Id, turn.LeaseGeneration) || untilKeepAlive < PollInterval ? untilKeepAlive : PollInterval;
    }

    internal DateTimeOffset Now => this.Clock.GetUtcNow();

    internal TimeProvider TimeProvider => this.Clock;

    private static ChatRefusal? Refusal(ChatTurnEventRead read) => read.Outcome switch
    {
        ChatTurnEventReadOutcome.Found => null,
        ChatTurnEventReadOutcome.TurnNotFound => TurnNotFound,
        _ => ConversationNotFound,
    };
}

/// <summary>The caller and the turn of an event stream.</summary>
internal sealed record ChatTurnEventReader(Guid UserId, Guid ClientId, Guid ConversationId, Guid TurnId);

/// <summary>The event stream of a turn: the stored events after a sequence, then the new events until the final event.</summary>
public sealed class ChatTurnEventStream : IDisposable
{
    private readonly int _afterSequence;
    private readonly Task _changed;
    private readonly ChatTurnEventFeed _feed;
    private readonly ChatTurnEventRead _first;
    private readonly ChatTurnEventReader _reader;
    private readonly IDisposable? _open;
    private readonly ChatTurnEventSubscription _subscription;

    internal ChatTurnEventStream(
        ChatTurnEventFeed feed,
        ChatTurnEventSubscription subscription,
        ChatTurnEventReader reader,
        int afterSequence,
        ChatTurnEventRead first,
        Task changed,
        IDisposable? open)
    {
        this._feed = feed;
        this._subscription = subscription;
        this._reader = reader;
        this._afterSequence = afterSequence;
        this._first = first;
        this._changed = changed;
        this._open = open;
    }

    /// <summary>Whether the turn ended and the reader already received its final event, so the stream would hold no event.</summary>
    public bool HasNothingToSend => this._first.Turn!.HasEnded && ChatTurnEventFeed.Deliverable(this._first, this._afterSequence).Count == 0;

    /// <summary>
    ///     Returns the events in order and a keep-alive after each <see cref="ChatTurnEventFeed.KeepAliveInterval" /> without
    ///     an event. The enumeration ends after the final event of the turn, when the conversation is deleted, or when the
    ///     caller cancels it.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async IAsyncEnumerable<ChatTurnStreamItem> ReadAllAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var after = this._afterSequence;
        var read = this._first;
        var changed = this._changed;
        var lastWrite = this._feed.Now;
        while (true)
        {
            foreach (var turnEvent in ChatTurnEventFeed.Deliverable(read, after))
            {
                yield return new ChatTurnStreamItem(turnEvent);
                after = turnEvent.Sequence;
                lastWrite = this._feed.Now;
                if (ChatTurnEventTypes.IsFinal(turnEvent.Type))
                {
                    yield break;
                }
            }

            // The turn ended, and the reader already received its final event.
            if (read.Turn!.HasEnded)
            {
                yield break;
            }

            var keepAliveAt = lastWrite + ChatTurnEventFeed.KeepAliveInterval;
            await ChatTurnWaits.UntilAsync(changed, this._feed.WaitBeforeNextRead(read.Turn, keepAliveAt), this._feed.TimeProvider, ct)
                .ConfigureAwait(false);
            if (this._feed.Now >= keepAliveAt)
            {
                yield return ChatTurnStreamItem.KeepAlive;
                lastWrite = this._feed.Now;
            }

            changed = this._subscription.Changed;
            read = await this._feed.ReadEventsAsync(this._reader, after, ct).ConfigureAwait(false);
            if (read.Outcome != ChatTurnEventReadOutcome.Found)
            {
                // The user deleted the conversation, or lost the role in the client, while the stream was open.
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        this._subscription.Dispose();
        this._open?.Dispose();
    }
}

/// <summary>The waits of the readers and writers of the events of a turn.</summary>
internal static class ChatTurnWaits
{
    /// <summary>Waits until the task completes or the timeout passes, whichever comes first.</summary>
    /// <returns>Whether the task completed.</returns>
    public static async Task<bool> UntilAsync(Task task, TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        if (task.IsCompleted)
        {
            return true;
        }

        if (timeout > TimeSpan.Zero)
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(timeout, time, timer.Token);
            await Task.WhenAny(task, delay).ConfigureAwait(false);
            await timer.CancelAsync().ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return task.IsCompleted;
    }
}
