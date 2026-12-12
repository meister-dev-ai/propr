// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Collections.Concurrent;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The stop signals of the turns that this instance runs.</summary>
/// <remarks>
///     The stop endpoint sets the stop flag in the row of the turn on whichever instance receives the request. When this
///     instance runs the turn, the endpoint also cancels the run here at once; otherwise the heartbeat of the instance that
///     runs the turn reads the flag. A run of an older lease generation can still unwind while the next generation runs,
///     so the registry keeps one signal per run, and a stop cancels every run of the turn.
/// </remarks>
public sealed class ChatTurnCancellationRegistry
{
    private readonly ConcurrentDictionary<(Guid TurnId, long Generation), CancellationTokenSource> _running = new();

    /// <summary>Registers the run of a turn and returns its stop signal.</summary>
    /// <param name="turnId">The turn.</param>
    /// <param name="generation">The lease generation of the run.</param>
    public CancellationTokenSource Register(Guid turnId, long generation)
    {
        var source = new CancellationTokenSource();
        this._running[(turnId, generation)] = source;
        return source;
    }

    /// <summary>Signals the stop to every run of a turn that this instance runs.</summary>
    /// <param name="turnId">The turn.</param>
    /// <returns>Whether this instance runs the turn.</returns>
    public bool Cancel(Guid turnId)
    {
        var cancelled = false;
        foreach (var (run, source) in this._running)
        {
            if (run.TurnId != turnId)
            {
                continue;
            }

            try
            {
                source.Cancel();
                cancelled = true;
            }
            catch (ObjectDisposedException)
            {
                // The run ended between the lookup and the signal.
            }
        }

        return cancelled;
    }

    /// <summary>Removes the stop signal of a run that ended.</summary>
    /// <param name="turnId">The turn.</param>
    /// <param name="generation">The lease generation of the run.</param>
    /// <param name="source">The signal that <see cref="Register" /> returned for the run.</param>
    public void Remove(Guid turnId, long generation, CancellationTokenSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        this._running.TryRemove(new KeyValuePair<(Guid, long), CancellationTokenSource>((turnId, generation), source));
    }

    /// <summary>Whether this instance runs the turn under a lease generation.</summary>
    /// <param name="turnId">The turn.</param>
    /// <param name="generation">
    ///     The lease generation of the turn in the database. A run of an older generation on this instance does not count,
    ///     because another instance can hold the current one.
    /// </param>
    public bool IsRunning(Guid turnId, long generation) => this._running.ContainsKey((turnId, generation));
}
