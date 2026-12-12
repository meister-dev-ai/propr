// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Collections.Concurrent;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using Microsoft.Extensions.Hosting;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Runs the copies of repositories for the chat, one per commit, independent of the turns that wait for them.</summary>
/// <remarks>
///     The first copy of a large repository can take longer than a turn may run. If the copy ended with the turn, each
///     further turn would start it again and the chat could never read the repository. A copy therefore ends when it is
///     complete, when it fails or when the instance stops.
/// </remarks>
internal sealed class ChatRepositoryPreparations(IHostApplicationLifetime lifetime)
{
    private readonly ConcurrentDictionary<(string Path, int? MaxMegabytes), Lazy<Task<RepositoryCheckoutFailure?>>> _running = new();

    /// <summary>
    ///     Waits for the running copy of a commit, or starts one. Callers with different connections share a copy, and a
    ///     host can refuse one of these connections. When the copy of another caller fails, this caller therefore runs its own
    ///     copy once.
    /// </summary>
    /// <param name="target">The commit.</param>
    /// <param name="prepare">Copies the commit with the connection of the caller.</param>
    public async Task<RepositoryCheckoutFailure?> RunAsync(
        RepositoryCheckoutTarget target,
        Func<CancellationToken, Task<RepositoryCheckoutFailure?>> prepare)
    {
        var key = (target.Path, target.Request.MaxRepositoryMegabytes);
        var own = new Lazy<Task<RepositoryCheckoutFailure?>>(() => Task.Run(RunOnceAsync));
        while (true)
        {
            var running = this._running.GetOrAdd(key, own);
            var failure = await running.Value.ConfigureAwait(false);
            if (failure is not RepositoryCheckoutFailure.Failed || running == own)
            {
                return failure;
            }
        }

        async Task<RepositoryCheckoutFailure?> RunOnceAsync()
        {
            try
            {
                return await prepare(lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            finally
            {
                this._running.TryRemove(key, out _);
            }
        }
    }
}
