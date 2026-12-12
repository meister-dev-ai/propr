// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Observability;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>
///     Deletes the temporary copies of the PR view that nobody viewed for the idle time, and the copies of inactive
///     connections, every <see cref="PullRequestViewCopyOptions.PurgeInterval" />. Every
///     <see cref="PullRequestReviewMarks.PurgeInterval" />, it also deletes the reviewed marks and the drafts of
///     reviews of pull requests that were merged or closed more than <see cref="PullRequestReviewMarks.Retention" /> ago.
/// </summary>
/// <remarks>
///     Every instance runs the worker. The delete is idempotent and takes the lock of each copy, so the instances need no
///     further coordination. A copy counts as idle when its stored view time lies more than the idle time plus the
///     view-write interval in the past, because a view within that interval is not written. With an idle time of zero,
///     the worker deletes every copy, so copies stored before the setting changed do not outlive it.
/// </remarks>
public sealed partial class PullRequestViewCopyPurgeWorker(
    IServiceScopeFactory scopes,
    IOptions<PullRequestViewCopyOptions> options,
    TimeProvider clock,
    ILogger<PullRequestViewCopyPurgeWorker> logger) : BackgroundService
{
    /// <summary>Deletes the idle copies and the copies of inactive connections once.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted copies.</returns>
    public async Task<int> PurgeOnceAsync(CancellationToken ct)
    {
        using var background = BackgroundActivityScope.Begin();
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IPullRequestViewCopyStore>();
        if (store is null)
        {
            return 0;
        }

        return await store.PurgeAsync(options.Value.IdleBefore(clock.GetUtcNow()), ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Deletes the reviewed marks of pull requests that were merged or closed more than
    ///     <see cref="PullRequestReviewMarks.Retention" /> ago, and the older marks on pull requests that the index of
    ///     their client does not list, once.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted marks.</returns>
    public async Task<int> PurgeReviewMarksOnceAsync(CancellationToken ct)
    {
        using var background = BackgroundActivityScope.Begin();
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IPullRequestReviewMarkStore>();
        if (store is null)
        {
            return 0;
        }

        return await store.PurgeAsync(clock.GetUtcNow() - PullRequestReviewMarks.Retention, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Deletes the drafts of reviews on pull requests that were merged or closed more than
    ///     <see cref="PullRequestReviewDrafts.Retention" /> ago, and the older drafts on pull requests that the index of
    ///     their client does not list, once.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted drafts.</returns>
    public async Task<int> PurgeReviewDraftsOnceAsync(CancellationToken ct)
    {
        using var background = BackgroundActivityScope.Begin();
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IPullRequestReviewDraftStore>();
        return store is null ? 0 : await store.PurgeAsync(clock.GetUtcNow() - PullRequestReviewDrafts.Retention, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PullRequestViewCopyOptions.PurgeInterval, clock);
        var marksDueAt = DateTimeOffset.MinValue;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    var deleted = await this.PurgeOnceAsync(stoppingToken).ConfigureAwait(false);
                    if (deleted > 0)
                    {
                        LogPurged(logger, deleted);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // A failed sweep leaves the copies for the next one and keeps the worker running.
                    LogPurgeFailed(logger, ex);
                }

                if (clock.GetUtcNow() < marksDueAt)
                {
                    continue;
                }

                // A failed sweep of the marks is tried again at the next interval of the marks.
                marksDueAt = clock.GetUtcNow() + PullRequestReviewMarks.PurgeInterval;
                try
                {
                    var deletedMarks = await this.PurgeReviewMarksOnceAsync(stoppingToken).ConfigureAwait(false);
                    if (deletedMarks > 0)
                    {
                        LogMarksPurged(logger, deletedMarks);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogMarksPurgeFailed(logger, ex);
                }

                try
                {
                    var deletedDrafts = await this.PurgeReviewDraftsOnceAsync(stoppingToken).ConfigureAwait(false);
                    if (deletedDrafts > 0)
                    {
                        LogDraftsPurged(logger, deletedDrafts);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogDraftsPurgeFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deleted {Count} temporary copies of the PR view.")]
    private static partial void LogPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The purge of the temporary copies of the PR view failed.")]
    private static partial void LogPurgeFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deleted {Count} expired reviewed marks of the PR view.")]
    private static partial void LogMarksPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The purge of the expired reviewed marks of the PR view failed.")]
    private static partial void LogMarksPurgeFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deleted {Count} expired drafts of reviews of the PR view.")]
    private static partial void LogDraftsPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The purge of the expired drafts of reviews of the PR view failed.")]
    private static partial void LogDraftsPurgeFailed(ILogger logger, Exception ex);
}
