// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using System.Threading.Channels;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>A refresh that the index queues: the repositories of a client, or the pull requests of one source.</summary>
/// <param name="Kind">What to refresh.</param>
/// <param name="Id">The client or the source.</param>
public readonly record struct PullRequestIndexRefresh(PullRequestIndexRefreshKind Kind, Guid Id);

/// <summary>What a queued refresh reads.</summary>
public enum PullRequestIndexRefreshKind
{
    /// <summary>The repositories of the scopes of a client.</summary>
    Client,

    /// <summary>The pull requests of one repository of a client.</summary>
    Source,
}

/// <summary>
///     The in-process queue of index refreshes. A list request queues the refreshes that are due and returns the
///     stored pull requests at once; the refresh worker reads the queue. A refresh that is queued already is not queued
///     a second time.
/// </summary>
public sealed class PullRequestIndexRefreshQueue
{
    private readonly Channel<PullRequestIndexRefresh> _channel = Channel.CreateUnbounded<PullRequestIndexRefresh>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly ConcurrentDictionary<PullRequestIndexRefresh, byte> _queued = new();

    /// <summary>Queues a refresh unless the same refresh waits in the queue.</summary>
    /// <returns>True when the refresh was queued.</returns>
    public bool Enqueue(PullRequestIndexRefresh refresh)
    {
        if (!this._queued.TryAdd(refresh, 0))
        {
            return false;
        }

        if (this._channel.Writer.TryWrite(refresh))
        {
            return true;
        }

        this._queued.TryRemove(refresh, out _);
        return false;
    }

    /// <summary>Whether the refresh waits in the queue or runs.</summary>
    public bool IsPending(PullRequestIndexRefresh refresh) => this._queued.ContainsKey(refresh);

    /// <summary>Reads the queued refreshes until cancellation.</summary>
    public IAsyncEnumerable<PullRequestIndexRefresh> ReadAllAsync(CancellationToken ct) => this._channel.Reader.ReadAllAsync(ct);

    /// <summary>Marks a refresh as finished, so the same refresh can be queued again.</summary>
    public void Complete(PullRequestIndexRefresh refresh) => this._queued.TryRemove(refresh, out _);
}
