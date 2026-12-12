// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Observability;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Api.Features.PullRequestIndex;

/// <summary>
///     Removes the pull requests that the index keeps no longer when the host starts and then every
///     <see cref="PullRequestIndexOptions.PruneInterval" />: the merged and closed pull requests last changed more than
///     <see cref="PullRequestIndexOptions.History" /> ago, and the pull requests of a repository whose last refresh
///     without a failure lies more than that in the past.
/// </summary>
/// <remarks>
///     A refresh also removes the merged and closed pull requests of its repository, but refreshes run only while
///     somebody opens the list. Without this worker, the index kept the pull requests of a client that nobody looked at,
///     with their titles, authors and reviewers, until the client or the connection was deleted. Every instance runs the
///     worker; the store skips the sources that another instance prunes at the same time.
/// </remarks>
public sealed partial class PullRequestIndexPruneWorker(
    IServiceScopeFactory scopes,
    IOptions<PullRequestIndexOptions> options,
    TimeProvider clock,
    ILogger<PullRequestIndexPruneWorker> logger) : BackgroundService
{
    /// <summary>Removes the pull requests that are older than the history period once.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of removed pull requests.</returns>
    public async Task<int> PruneOnceAsync(CancellationToken ct)
    {
        using var background = BackgroundActivityScope.Begin();
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IPullRequestIndexStore>();
        if (store is null)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        return await store.PruneAsync(now - options.Value.History, now, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // An instance that restarts more often than the interval still prunes, so the first run starts with the host.
        await Task.Yield();
        var interval = options.Value.PruneInterval > TimeSpan.Zero ? options.Value.PruneInterval : TimeSpan.FromHours(1);
        using var timer = new PeriodicTimer(interval, clock);
        try
        {
            do
            {
                try
                {
                    var removed = await this.PruneOnceAsync(stoppingToken).ConfigureAwait(false);
                    if (removed > 0)
                    {
                        LogPruned(logger, removed);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // A failed run leaves the pull requests for the next one and keeps the worker running.
                    LogPruneFailed(logger, ex);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Removed {Count} pull requests from the pull request index.")]
    private static partial void LogPruned(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The prune of the pull request index failed.")]
    private static partial void LogPruneFailed(ILogger logger, Exception ex);
}
