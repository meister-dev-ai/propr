// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Collections.Concurrent;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Observability;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Api.Features.Chat.Workers;

/// <summary>Runs the chat turns of this instance in the background, one slot per running turn.</summary>
/// <remarks>
///     <para>
///         The message endpoint of this instance wakes the worker through <see cref="ChatTurnQueue" />, and the worker then
///         claims the oldest queued turn, so a new turn does not pass a turn that waits longer. Every
///         <see cref="ChatTurnOptions.SweepInterval" />, it requeues the running turns whose lease expired and claims
///         queued turns, oldest first, that waited longer than <see cref="ChatTurnOptions.SweepQueueAge" />: turns whose
///         receiving instance stopped before the claim, turns that waited for a free slot and turns that a lost instance
///         left behind. When a slot frees, the worker claims the oldest queued turn at once.
///     </para>
///     <para>
///         The instance runs at most <see cref="ChatTurnOptions.MaxRunningTurnsPerInstance" /> turns at once. A heartbeat
///         renews the lease of each running turn and reads its stop flag, and <see cref="ChatTurnCancellationRegistry" />
///         lets the stop endpoint of this instance cancel a turn at once. When the instance stops, the worker cancels its
///         running turns and hands them back to the queue without counting a loss, so another worker or the same instance
///         after its restart continues them.
///     </para>
///     <para>
///         A claim is not cancelled by the stop of the host, because the database can apply the claim before the
///         cancellation arrives, and the turn would then wait for the expiry of its lease. A claim that arrives after the
///         stop began is handed back at once. The worker tracks each run by its turn and its lease generation. The work of a
///         run includes the refill of its slot with the claim of the next turn, and the worker stops after the last of this
///         work has ended.
///     </para>
/// </remarks>
public sealed partial class ChatTurnWorker : BackgroundService
{
    private readonly ChatTurnCancellationRegistry _cancellations;
    private readonly IChatTurnLeaseStore _leases;
    private readonly ILogger<ChatTurnWorker> _logger;
    private readonly ChatTurnOptions _options;
    private readonly string _owner = $"{Environment.MachineName}:{Environment.ProcessId}";
    private readonly ChatTurnQueue _queue;
    private readonly ConcurrentDictionary<(Guid TurnId, long Generation), byte> _runs = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly ChatTurnEventSignal? _signal;
    private readonly ChatTelemetry? _telemetry;
    private readonly SemaphoreSlim _slots;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<long, Task> _work = new();
    private long _arrivals;
    private CancellationToken _stopping;
    private long _workIds;

    /// <summary>Creates the worker.</summary>
    public ChatTurnWorker(
        ChatTurnQueue queue,
        IChatTurnLeaseStore leases,
        ChatTurnCancellationRegistry cancellations,
        IServiceScopeFactory scopes,
        IOptions<ChatTurnOptions> options,
        TimeProvider time,
        ILogger<ChatTurnWorker> logger,
        ChatTurnEventSignal? signal = null,
        ChatTelemetry? telemetry = null)
    {
        this._telemetry = telemetry;
        ArgumentNullException.ThrowIfNull(options);
        this._signal = signal;
        this._queue = queue;
        this._leases = leases;
        this._cancellations = cancellations;
        this._scopes = scopes;
        this._options = options.Value;
        this._time = time;
        this._logger = logger;
        this._slots = new SemaphoreSlim(this._options.MaxRunningTurnsPerInstance, this._options.MaxRunningTurnsPerInstance);
    }

    /// <summary>The number of turns that this instance runs.</summary>
    public int RunningTurns => this._runs.Count;

    /// <summary>The owner name of the leases of this instance, as <c>{MachineName}:{ProcessId}</c>.</summary>
    public string Owner => this._owner;

    /// <inheritdoc />
    public override void Dispose()
    {
        this._slots.Dispose();
        base.Dispose();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        this._stopping = stoppingToken;
        await Task.Yield();
        try
        {
            await Task.WhenAll(this.ReadQueueAsync(stoppingToken), this.SweepAsync(stoppingToken)).ConfigureAwait(false);
        }
        finally
        {
            // The runs see the stop of the host, end their model calls and hand their turns back. The work of a run includes
            // the refill of its slot, and a run that the refill claims registers its own work before the refill ends, so the
            // loop also waits for a claim in flight and for the run that it starts.
            while (!this._work.IsEmpty)
            {
                LogWaitingForWork(this._logger, this._work.Count);
                await Task.WhenAll(this._work.Values).ConfigureAwait(false);
            }
        }
    }

    private async Task ReadQueueAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var turnId in this._queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                // A turn without a free slot stays queued, and the first slot that frees claims the oldest queued turn.
                Interlocked.Increment(ref this._arrivals);
                if (!await this.FillSlotsAsync(TimeSpan.Zero).ConfigureAwait(false))
                {
                    LogArrivalWithoutSlot(this._logger, turnId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(this._options.SweepInterval, this._time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await this.SweepOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // A failed sweep leaves the turns for the next sweep and keeps the worker running.
                LogSweepFailed(this._logger, ex);
            }
        }
    }

    private async Task SweepOnceAsync(CancellationToken stoppingToken)
    {
        using var background = BackgroundActivityScope.Begin();
        foreach (var expired in await this._leases.ListExpiredAsync(stoppingToken).ConfigureAwait(false))
        {
            var outcome = await this._leases.TryRequeueExpiredAsync(expired, this._options.MaxInstanceLosses, stoppingToken).ConfigureAwait(false);
            if (outcome != ChatTurnRequeueOutcome.Unchanged)
            {
                LogRequeued(this._logger, expired.TurnId, outcome);
                this.CountSweep(outcome);
            }
        }

        await this.FillSlotsAsync(this._options.SweepQueueAge).ConfigureAwait(false);
    }

    private void CountSweep(ChatTurnRequeueOutcome outcome)
    {
        switch (outcome)
        {
            case ChatTurnRequeueOutcome.Requeued:
                this._telemetry?.TurnRequeued(released: false);
                break;
            case ChatTurnRequeueOutcome.Failed:
                this._telemetry?.TurnEnded(ChatTurnStatus.Failed);
                break;
            case ChatTurnRequeueOutcome.Stopped:
                this._telemetry?.TurnEnded(ChatTurnStatus.Stopped);
                break;
        }
    }

    // Claims queued turns, oldest first, while a slot is free, and returns whether a slot was free. When a turn arrives while
    // the claim of a slot finds no turn, the arrival finds no free slot, so the slot claims again without a queue age.
    private async Task<bool> FillSlotsAsync(TimeSpan minimumQueueAge)
    {
        var free = false;
        while (!this._stopping.IsCancellationRequested && this._slots.Wait(0))
        {
            free = true;
            var arrivals = Interlocked.Read(ref this._arrivals);
            if (await this.ClaimIntoSlotAsync(minimumQueueAge).ConfigureAwait(false))
            {
                continue;
            }

            if (Interlocked.Read(ref this._arrivals) == arrivals)
            {
                break;
            }

            minimumQueueAge = TimeSpan.Zero;
        }

        return free;
    }

    // Runs the claimed turn in the slot that the caller took, or gives the slot back when the claim found no turn or the
    // host began to stop.
    private async Task<bool> ClaimIntoSlotAsync(TimeSpan minimumQueueAge)
    {
        ChatTurnClaim? claimed;
        try
        {
            claimed = await this._leases.TryClaimNextAsync(this._owner, this._options.LeaseDuration, minimumQueueAge, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this._slots.Release();
            LogClaimFailed(this._logger, ex);
            return false;
        }

        if (claimed is null)
        {
            this._slots.Release();
            return false;
        }

        if (this._stopping.IsCancellationRequested)
        {
            await this.HandBackAsync(claimed).ConfigureAwait(false);
            this._slots.Release();
            return false;
        }

        LogClaimed(this._logger, claimed.TurnId, claimed.Lease.Owner, claimed.Lease.Generation);
        var run = (claimed.TurnId, claimed.Lease.Generation);
        this._runs[run] = 0;
        this.Track(async () =>
        {
            try
            {
                await this.RunTurnAsync(claimed).ConfigureAwait(false);
            }
            finally
            {
                this._runs.TryRemove(run, out _);
                this._slots.Release();
                await this.FillSlotsAsync(TimeSpan.Zero).ConfigureAwait(false);
            }
        });
        return true;
    }

    // Starts work that the stop of the worker waits for. The work is registered before it can end and remove itself.
    private void Track(Func<Task> work)
    {
        var id = Interlocked.Increment(ref this._workIds);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this._work[id] = Task.Run(async () =>
        {
            await registered.Task.ConfigureAwait(false);
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogWorkFailed(this._logger, ex);
            }
            finally
            {
                this._work.TryRemove(id, out _);
            }
        });
        registered.SetResult();
    }

    // A planned stop of the instance hands the turn back without counting a loss. The hand-back is not cancelled, because
    // the host already stops.
    private async Task HandBackAsync(ChatTurnClaim claim)
    {
        try
        {
            var released = await this._leases.TryReleaseAsync(claim.Lease, CancellationToken.None).ConfigureAwait(false);
            LogHandedBack(this._logger, claim.TurnId, released);
            if (released)
            {
                this._telemetry?.TurnRequeued(released: true);
            }
        }
        catch (Exception ex)
        {
            // The lease expires, and a sweep requeues the turn and counts the loss.
            LogHandBackFailed(this._logger, claim.TurnId, ex);
        }
    }

    private async Task RunTurnAsync(ChatTurnClaim claim)
    {
        using var background = BackgroundActivityScope.Begin();
        var stop = this._cancellations.Register(claim.TurnId, claim.Lease.Generation);
        try
        {
            await using var heartbeat = ChatTurnLeaseHeartbeat.Start(claim.Lease, this._leases, this._options, this._time, this._logger);
            using var stopRequested = CancellationTokenSource.CreateLinkedTokenSource(heartbeat.StopRequested, stop.Token);
            await using var scope = this._scopes.CreateAsyncScope();
            var runner = scope.ServiceProvider.GetRequiredService<IChatTurnRunner>();
            var outcome = await runner.RunAsync(claim, new ChatTurnRunSignals(heartbeat.LeaseLost, stopRequested.Token, this._stopping))
                .ConfigureAwait(false);
            if (outcome == ChatTurnRunOutcome.Interrupted)
            {
                await this.HandBackAsync(claim).ConfigureAwait(false);
            }
            else if (outcome == ChatTurnRunOutcome.LeaseLost)
            {
                LogLeaseLost(this._logger, claim.TurnId);
            }
        }
        catch (Exception ex)
        {
            // The lease expires, and a sweep requeues the turn and counts the loss.
            LogRunFailed(this._logger, claim.TurnId, ex);
        }
        finally
        {
            this._cancellations.Remove(claim.TurnId, claim.Lease.Generation, stop);
            stop.Dispose();

            // A reader of the events on this instance waits for the signal while the turn runs here. After a run without
            // a final event, such as a lost lease or a hand-back, the reader reads the events every 500 milliseconds
            // again, because another instance continues the turn.
            this._signal?.Notify(claim.TurnId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sweep of the chat turns failed.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The claim of a chat turn failed.")]
    private static partial void LogClaimFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "The sweep took back chat turn {TurnId} after the expiry of its lease: {Outcome}.")]
    private static partial void LogRequeued(ILogger logger, Guid turnId, ChatTurnRequeueOutcome outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {Owner} claimed chat turn {TurnId} with lease generation {Generation}.")]
    private static partial void LogClaimed(ILogger logger, Guid turnId, string owner, long generation);

    [LoggerMessage(Level = LogLevel.Information, Message = "The instance stops and handed chat turn {TurnId} back to the queue: {Released}.")]
    private static partial void LogHandedBack(ILogger logger, Guid turnId, bool released);

    [LoggerMessage(Level = LogLevel.Information, Message = "The run of chat turn {TurnId} ended without a write after the loss of its lease.")]
    private static partial void LogLeaseLost(ILogger logger, Guid turnId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The run of chat turn {TurnId} failed.")]
    private static partial void LogRunFailed(ILogger logger, Guid turnId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The hand-back of chat turn {TurnId} failed, so the turn waits for the expiry of its lease.")]
    private static partial void LogHandBackFailed(ILogger logger, Guid turnId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The chat turn worker stops after {PendingWork} runs and claims of this instance end and hand their turns back.")]
    private static partial void LogWaitingForWork(ILogger logger, int pendingWork);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Chat turn {TurnId} arrived while every slot of this instance was busy, so the next free slot claims the oldest queued turn.")]
    private static partial void LogArrivalWithoutSlot(ILogger logger, Guid turnId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The work of the chat turn worker after a run failed.")]
    private static partial void LogWorkFailed(ILogger logger, Exception exception);
}
