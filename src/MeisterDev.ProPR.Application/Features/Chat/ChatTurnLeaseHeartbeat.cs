// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Renews the lease of a running turn on its own timer and reads the stop flag of the turn with each renewal.</summary>
/// <remarks>
///     <para>
///         A renewal that finds another owner or generation, an ended turn or no row because the user deleted the
///         conversation signals <see cref="LeaseLost" /> at once. A renewal that fails with an error counts, and the
///         configured number of failures in a row signals <see cref="LeaseLost" /> as well, because the lease expires during
///         them. A renewal that reads the stop flag signals <see cref="StopRequested" /> and keeps renewing, so the worker
///         can store the stopped answer under its lease.
///     </para>
///     <para>
///         The lease lasts at least until the time at which the heartbeat started, or sent its last confirmed renewal, plus
///         the lease duration. A renewal that has not answered by then signals <see cref="LeaseLost" />, also when the call
///         to the database does not return, because another worker can requeue and continue the turn from that time on.
///     </para>
/// </remarks>
public sealed partial class ChatTurnLeaseHeartbeat : IAsyncDisposable
{
    private readonly CancellationTokenSource _leaseLost = new();
    private readonly CancellationTokenSource _stopRequested = new();
    private readonly ChatTurnLease _lease;
    private readonly IChatTurnLeaseStore _store;
    private readonly ChatTurnOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping;
    private readonly Task _loop;
    private int _disposed;

    private ChatTurnLeaseHeartbeat(
        ChatTurnLease lease,
        IChatTurnLeaseStore store,
        ChatTurnOptions options,
        TimeProvider time,
        ILogger logger,
        CancellationToken stoppingToken)
    {
        this._lease = lease;
        this._store = store;
        this._options = options;
        this._time = time;
        this._logger = logger;
        this._stopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        this._loop = Task.Run(() => this.RunAsync(this._stopping.Token), CancellationToken.None);
    }

    /// <summary>Signalled when the worker no longer holds the lease or the turn is deleted.</summary>
    public CancellationToken LeaseLost => this._leaseLost.Token;

    /// <summary>Signalled when a renewal reads the stop flag of the turn.</summary>
    public CancellationToken StopRequested => this._stopRequested.Token;

    /// <summary>Starts the renewals of a lease.</summary>
    /// <param name="lease">The lease of the worker.</param>
    /// <param name="store">The lease store.</param>
    /// <param name="options">The timing of the renewals.</param>
    /// <param name="time">The clock of the renewal timer.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="stoppingToken">Ends the renewals, for example when the instance stops.</param>
    public static ChatTurnLeaseHeartbeat Start(
        ChatTurnLease lease,
        IChatTurnLeaseStore store,
        ChatTurnOptions options,
        TimeProvider time,
        ILogger logger,
        CancellationToken stoppingToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        return new ChatTurnLeaseHeartbeat(lease, store, options, time, logger, stoppingToken);
    }

    /// <summary>Ends the renewals and waits for a renewal in progress.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 1)
        {
            return;
        }

        await this._stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await this._loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The end of the renewals cancels the delay of the loop.
        }

        this._stopping.Dispose();
        this._leaseLost.Dispose();
        this._stopRequested.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        var confirmedUntil = this._time.GetUtcNow() + this._options.LeaseDuration;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(this._options.HeartbeatInterval, this._time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var sentAt = this._time.GetUtcNow();
            var remaining = confirmedUntil - sentAt;
            if (remaining <= TimeSpan.Zero)
            {
                LogLeaseUnconfirmed(this._logger, this._lease.TurnId, this._lease.Generation);
                await this._leaseLost.CancelAsync().ConfigureAwait(false);
                return;
            }

            ChatTurnRenewal renewal;
            using var deadline = new CancellationTokenSource(remaining, this._time);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            Task<ChatTurnRenewal>? renewing = null;
            try
            {
                renewing = this._store.TryRenewAsync(this._lease, this._options.LeaseDuration, attempt.Token);
                renewal = await renewing.WaitAsync(attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Observe(renewing);
                return;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // The renewal did not answer before the lease could expire, so the worker can no longer rely on the lease.
                Observe(renewing);
                LogLeaseUnconfirmed(this._logger, this._lease.TurnId, this._lease.Generation);
                await this._leaseLost.CancelAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                failures++;
                LogRenewalFailed(this._logger, this._lease.TurnId, failures, ex);
                if (failures >= this._options.MaxFailedRenewals)
                {
                    await this._leaseLost.CancelAsync().ConfigureAwait(false);
                    return;
                }

                continue;
            }

            if (!renewal.Renewed)
            {
                LogLeaseLost(this._logger, this._lease.TurnId, this._lease.Generation);
                await this._leaseLost.CancelAsync().ConfigureAwait(false);
                return;
            }

            failures = 0;
            confirmedUntil = sentAt + this._options.LeaseDuration;
            if (renewal.StopRequested && !this._stopRequested.IsCancellationRequested)
            {
                await this._stopRequested.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    // A renewal that the heartbeat stopped waiting for can still fail later, and its exception is observed here.
    private static void Observe(Task? renewing) =>
        _ = renewing?.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The renewal {Failures} of the lease of chat turn {TurnId} failed.")]
    private static partial void LogRenewalFailed(ILogger logger, Guid turnId, int failures, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The worker lost the lease of chat turn {TurnId} in generation {Generation}, or the turn is deleted.")]
    private static partial void LogLeaseLost(ILogger logger, Guid turnId, long generation);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "No renewal of the lease of chat turn {TurnId} in generation {Generation} answered before the lease could expire.")]
    private static partial void LogLeaseUnconfirmed(ILogger logger, Guid turnId, long generation);
}
