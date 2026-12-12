// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Threading.Channels;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The in-process channel through which the message endpoint hands a new turn to the worker of the same instance.</summary>
/// <remarks>
///     The channel holds the ids of turns that are already stored as queued, so a full channel or a stopped instance loses
///     no turn: the sweep of a worker claims every turn that waited longer than its queue age. The channel drops a new id
///     when it is full and leaves that turn to the sweep.
/// </remarks>
public sealed class ChatTurnQueue
{
    private const int Capacity = 1024;

    private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });

    /// <summary>The ids of the turns that the instance received.</summary>
    public ChannelReader<Guid> Reader => this._channel.Reader;

    /// <summary>Hands a stored turn to the worker of this instance.</summary>
    /// <param name="turnId">The turn.</param>
    public void Enqueue(Guid turnId) => this._channel.Writer.TryWrite(turnId);
}
