// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Observability;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Api.Features.PullRequestIndex;

/// <summary>
///     Runs the refreshes that the pull request list queued, a configured number at a time, each in its own service
///     scope.
/// </summary>
public sealed partial class PullRequestIndexRefreshWorker(
    PullRequestIndexRefreshQueue queue,
    IServiceScopeFactory scopes,
    IOptions<PullRequestIndexOptions> options,
    ILogger<PullRequestIndexRefreshWorker> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var slots = new SemaphoreSlim(Math.Max(1, options.Value.Concurrency));
        var running = new List<Task>();
        try
        {
            await foreach (var refresh in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await slots.WaitAsync(stoppingToken).ConfigureAwait(false);
                running.RemoveAll(task => task.IsCompleted);
                running.Add(this.RunAsync(refresh, slots, stoppingToken));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private async Task RunAsync(PullRequestIndexRefresh refresh, SemaphoreSlim slots, CancellationToken ct)
    {
        var again = false;
        try
        {
            using var background = BackgroundActivityScope.Begin();
            await using var scope = scopes.CreateAsyncScope();
            var refresher = scope.ServiceProvider.GetRequiredService<PullRequestIndexRefresher>();
            again = await refresher.RunAsync(refresh, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogRefreshFailed(logger, refresh.Kind, refresh.Id, ex);
        }
        finally
        {
            // The queue refuses a refresh that is queued or running, so a refresh that a user forced while this one ran
            // is queued again once this one has left the queue.
            queue.Complete(refresh);
            if (again && !ct.IsCancellationRequested)
            {
                queue.Enqueue(refresh);
            }

            slots.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pull request index refresh of {Kind} {Id} failed.")]
    private static partial void LogRefreshFailed(ILogger logger, PullRequestIndexRefreshKind kind, Guid id, Exception ex);
}
