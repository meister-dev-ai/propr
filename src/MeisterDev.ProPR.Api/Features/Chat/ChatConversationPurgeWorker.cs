// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Observability;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>
///     Deletes the chat conversations whose last message is older than the retention period when the host starts and then
///     every <see cref="PurgeInterval" />. A tenant sets its own retention period, and a tenant without one gets the period of the
///     installation from <c>CHAT_RETENTION_DAYS</c>. In the same run, the worker deletes the events of every turn that ended
///     more than 15 minutes ago, because the stored messages then hold the result of the turn.
/// </summary>
/// <remarks>
///     <para>
///         The worker does not check the licensed capability <c>ai-chat</c>. The retention period limits how long ProPR keeps
///         the personal data in the conversations, so the conversations of an installation whose license lost the capability
///         are deleted on the same schedule.
///     </para>
///     <para>
///         Every instance runs the worker. The store deletes in batches and skips a conversation that another instance or
///         an append holds, so the instances need no further coordination.
///     </para>
/// </remarks>
public sealed partial class ChatConversationPurgeWorker(
    IServiceScopeFactory scopes,
    IOptions<ChatInstallationOptions> options,
    IOptions<ChatTurnOptions> turnOptions,
    TimeProvider clock,
    ILogger<ChatConversationPurgeWorker> logger) : BackgroundService
{
    /// <summary>The time between two runs of the purge.</summary>
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromMinutes(5);

    /// <summary>Deletes the expired conversations once.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted conversations.</returns>
    public async Task<int> PurgeOnceAsync(CancellationToken ct)
    {
        using var background = BackgroundActivityScope.Begin();
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IChatConversationStore>();
        if (store is null)
        {
            return 0;
        }

        return await store.PurgeExpiredAsync(clock.GetUtcNow(), options.Value.RetentionDays, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes the events of the turns that ended longer ago than the retention of events once.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted events.</returns>
    public async Task<int> PurgeEventsOnceAsync(CancellationToken ct)
    {
        using var background = BackgroundActivityScope.Begin();
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IChatTurnStore>();
        if (store is null)
        {
            return 0;
        }

        return await store.PurgeEventsAsync(clock.GetUtcNow() - turnOptions.Value.EventRetention, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // An instance that restarts more often than the interval still purges, so the first run starts with the host.
        await Task.Yield();
        using var timer = new PeriodicTimer(PurgeInterval, clock);
        try
        {
            do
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
                    // A failed run leaves the conversations for the next run and keeps the worker running.
                    LogPurgeFailed(logger, ex);
                }

                try
                {
                    var events = await this.PurgeEventsOnceAsync(stoppingToken).ConfigureAwait(false);
                    if (events > 0)
                    {
                        LogEventsPurged(logger, events);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogEventPurgeFailed(logger, ex);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} chat conversations after their retention period.")]
    private static partial void LogPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The purge of the expired chat conversations failed.")]
    private static partial void LogPurgeFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} events of ended chat turns.")]
    private static partial void LogEventsPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The purge of the events of ended chat turns failed.")]
    private static partial void LogEventPurgeFailed(ILogger logger, Exception ex);
}
