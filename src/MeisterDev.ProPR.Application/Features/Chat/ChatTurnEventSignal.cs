// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Wakes the readers of the events of a turn on this instance when this instance stored new events of the turn.</summary>
/// <remarks>
///     <para>
///         The event writer of the worker, the stop of a queued turn and the sweep that fails a turn notify the signal after
///         their transaction, and the worker notifies it when the run of a turn on this instance ends. A reader of the events
///         endpoint subscribes before its first read and takes <see cref="ChatTurnEventSubscription.Changed" /> before each
///         read, so a notification between the read and the wait still wakes it.
///     </para>
///     <para>
///         The signal works within one process. A reader on another instance reads the events every
///         <see cref="ChatTurnEventFeed.PollInterval" />, because the rows of the events are visible to every instance.
///     </para>
/// </remarks>
public sealed class ChatTurnEventSignal
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Watch> _watches = [];

    /// <summary>The number of turns with at least one subscribed reader.</summary>
    public int WatchedTurns
    {
        get
        {
            lock (this._gate)
            {
                return this._watches.Count;
            }
        }
    }

    /// <summary>Subscribes a reader to the notifications of a turn until the subscription is disposed.</summary>
    /// <param name="turnId">The turn.</param>
    public ChatTurnEventSubscription Subscribe(Guid turnId)
    {
        lock (this._gate)
        {
            if (!this._watches.TryGetValue(turnId, out var watch))
            {
                watch = new Watch();
                this._watches[turnId] = watch;
            }

            watch.Readers++;
            return new ChatTurnEventSubscription(this, turnId, watch);
        }
    }

    /// <summary>Wakes every reader of the turn on this instance. Without a subscribed reader, the call does nothing.</summary>
    /// <param name="turnId">The turn.</param>
    public void Notify(Guid turnId)
    {
        TaskCompletionSource pulse;
        lock (this._gate)
        {
            if (!this._watches.TryGetValue(turnId, out var watch))
            {
                return;
            }

            pulse = watch.Pulse;
            watch.Pulse = Watch.NewPulse();
        }

        pulse.TrySetResult();
    }

    internal Task Next(Watch watch)
    {
        lock (this._gate)
        {
            return watch.Pulse.Task;
        }
    }

    internal void Unsubscribe(Guid turnId, Watch watch)
    {
        lock (this._gate)
        {
            watch.Readers--;
            if (watch.Readers == 0)
            {
                this._watches.Remove(turnId);
            }
        }
    }

    /// <summary>The readers of one turn and the task that the next notification completes.</summary>
    internal sealed class Watch
    {
        public int Readers { get; set; }

        public TaskCompletionSource Pulse { get; set; } = NewPulse();

        // The continuations of a reader run on the thread pool, not on the thread of the writer that notifies.
        public static TaskCompletionSource NewPulse() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>The subscription of one reader to the notifications of a turn.</summary>
public sealed class ChatTurnEventSubscription : IDisposable
{
    private readonly ChatTurnEventSignal _signal;
    private readonly Guid _turnId;
    private readonly ChatTurnEventSignal.Watch _watch;
    private int _disposed;

    internal ChatTurnEventSubscription(ChatTurnEventSignal signal, Guid turnId, ChatTurnEventSignal.Watch watch)
    {
        this._signal = signal;
        this._turnId = turnId;
        this._watch = watch;
    }

    /// <summary>A task that completes at the first notification of the turn after this property was read.</summary>
    public Task Changed => this._signal.Next(this._watch);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 0)
        {
            this._signal.Unsubscribe(this._turnId, this._watch);
        }
    }
}
