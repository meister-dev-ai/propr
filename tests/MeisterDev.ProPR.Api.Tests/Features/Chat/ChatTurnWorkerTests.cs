// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MeisterDev.ProPR.Api.Features.Chat.Workers;
using MeisterDev.ProPR.Application.Features.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>
///     The worker of the chat turns with a lease store and a runner in memory: the claim from the channel, the slots of the
///     instance, the claim of the oldest waiting turn when a slot frees, the stop through the registry and the heartbeat, the
///     loss of the lease, the recovery through the sweep and the hand-back on shutdown.
/// </summary>
public sealed class ChatTurnWorkerTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time;
    private readonly MemoryLeaseStore _leases;
    private readonly ScriptedRunner _runner = new();
    private readonly ChatTurnQueue _queue = new();
    private readonly ChatTurnCancellationRegistry _cancellations = new();
    private readonly SignalLogger _logger = new();
    private ChatTelemetry? _telemetry;
    private ChatTurnWorker? _worker;

    public ChatTurnWorkerTests()
    {
        this._time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        this._leases = new MemoryLeaseStore(this._time);
    }

    public async ValueTask DisposeAsync()
    {
        if (this._worker is not null)
        {
            await this._worker.StopAsync(CancellationToken.None);
            this._worker.Dispose();
        }
    }

    [Fact]
    public async Task TheWorkerClaimsATurnFromItsChannelWithoutWaitingForTheSweep()
    {
        await this.StartAsync();
        var turn = this._leases.Queue();

        this._queue.Enqueue(turn);

        await this._runner.StartedAsync(turn);
        Assert.Equal(this._worker!.Owner, this._leases.Owner(turn));
    }

    // The third turn has no slot, so it stays queued; the channel drops it and leaves it to the first slot that frees.
    [Fact]
    public async Task TheWorkerRunsAtMostTheSlotsOfItsInstance()
    {
        await this.StartAsync(slots: 2);
        var turns = new[] { this._leases.Queue(), this._leases.Queue(), this._leases.Queue() };

        foreach (var turn in turns)
        {
            this._queue.Enqueue(turn);
        }

        await this._runner.StartedAsync(turns[0]);
        await this._runner.StartedAsync(turns[1]);
        await Task.Delay(200);
        Assert.Equal(2, this._runner.MaxConcurrent);
        Assert.True(this._leases.IsQueued(turns[2]));
        Assert.Equal(2, this._worker!.RunningTurns);
    }

    // The waiting turns were queued before the running turn ended, and no time passes, so only the claim of a freed slot
    // starts the next turn, and it starts the oldest.
    [Fact]
    public async Task AFreedSlotClaimsTheOldestWaitingTurnAtOnce()
    {
        await this.StartAsync(slots: 1);
        var running = this._leases.Queue();
        this._queue.Enqueue(running);
        await this._runner.StartedAsync(running);
        var older = this._leases.Queue();
        var newer = this._leases.Queue();
        this._queue.Enqueue(newer);
        await Task.Delay(100);
        Assert.True(this._leases.IsQueued(older));
        Assert.True(this._leases.IsQueued(newer));

        this._runner.Complete(running);

        await this._runner.StartedAsync(older);
        Assert.True(this._leases.IsQueued(newer));
        Assert.Contains(TimeSpan.Zero, this._leases.ClaimNextAges);
    }

    // The arrival of the newer turn wakes the worker, and the worker claims the oldest queued turn, so the newer turn does
    // not pass the older one.
    [Fact]
    public async Task AChannelArrivalClaimsTheOldestQueuedTurn()
    {
        await this.StartAsync(slots: 1);
        var older = this._leases.Queue();
        var newer = this._leases.Queue();

        this._queue.Enqueue(newer);

        await this._runner.StartedAsync(older);
        await this._leases.ClaimsReturnedAsync(1);
        Assert.True(this._leases.IsQueued(newer));
        Assert.False(this._runner.HasStarted(newer));
    }

    // The freed slot claims the next turn while the host begins to stop. The database applies the claim, and the stop must
    // neither lose the claimed turn nor end before the claim returns: the worker waits for the claim and hands the turn
    // back.
    [Fact]
    public async Task AShutdownWaitsForTheClaimOfAFreedSlotAndHandsTheClaimedTurnBack()
    {
        await this.StartAsync(slots: 1);
        var running = this._leases.Queue();
        this._queue.Enqueue(running);
        await this._runner.StartedAsync(running);
        var next = this._leases.Queue();
        var hold = this._leases.HoldNextClaim();
        this._runner.Complete(running);
        await hold.Entered.WaitAsync(Wait);
        var waiting = this._logger.WhenPendingWork();

        var stopping = this._worker!.StopAsync(CancellationToken.None);

        Assert.Same(waiting, await Task.WhenAny(stopping, waiting).WaitAsync(Wait));
        Assert.False(stopping.IsCompleted);
        hold.Release();
        await stopping.WaitAsync(Wait);
        Assert.Contains(next, this._leases.Released);
        Assert.True(this._leases.IsQueued(next));
        Assert.False(this._runner.HasStarted(next));
    }

    // The freed slot claims while the next turn is not yet stored, and the claim finds no turn. The turn arrives during that
    // claim and finds no free slot, so the slot claims again when its claim returns empty, without waiting for the sweep.
    [Fact]
    public async Task ATurnThatArrivesDuringAnEmptyClaimOfTheLastSlotIsClaimedWhenThatClaimReturns()
    {
        await this.StartAsync(slots: 1);
        var running = this._leases.Queue();
        this._queue.Enqueue(running);
        await this._runner.StartedAsync(running);
        var hold = this._leases.HoldNextClaim(afterTheQuery: true);
        this._runner.Complete(running);
        await hold.Entered.WaitAsync(Wait);
        var next = this._leases.Queue();
        var noSlot = this._logger.WhenArrivalWithoutSlot();

        this._queue.Enqueue(next);
        await noSlot.WaitAsync(Wait);
        hold.Release();

        await this._runner.StartedAsync(next);
    }

    // Another instance requeued the turn after its lease expired, and this worker claimed it again while the run of the
    // first generation still unwinds. The end of the old run leaves the new run tracked.
    [Fact]
    public async Task ASecondClaimOfTheSameTurnIsTrackedAsARunOfItsOwn()
    {
        await this.StartAsync(slots: 2);
        var turn = this._leases.Queue();
        this._queue.Enqueue(turn);
        await this._runner.StartedAsync(turn);
        this._leases.RequeueRunning(turn);
        this._queue.Enqueue(turn);
        await this._runner.StartedAsync(turn, generation: 2);
        Assert.Equal(2, this._worker!.RunningTurns);
        var claims = this._leases.ClaimsReturned;

        this._runner.Complete(turn);

        // The end of the old run frees its slot and claims again, after it stopped tracking the run.
        await this._leases.ClaimsReturnedAsync(claims + 1);
        Assert.Equal(1, this._worker.RunningTurns);
        Assert.False(this._runner.HasEnded(turn, generation: 2));
    }

    // The renewal does not return, so the heartbeat cannot confirm the lease; when the lease can expire, another worker can
    // continue the turn, and the run ends its model call.
    [Fact]
    public async Task ARenewalThatDoesNotAnswerBeforeTheLeaseCanExpireCancelsTheTurnAsLost()
    {
        await this.StartAsync();
        var turn = this._leases.Queue();
        this._leases.HangRenewals(turn);
        this._queue.Enqueue(turn);
        await this._runner.StartedAsync(turn);

        await this.AdvanceUntilAsync(() => this._runner.HasEnded(turn), TimeSpan.FromSeconds(3));

        Assert.Equal(Signal.LeaseLost, await this._runner.EndedAsync(turn));
        Assert.Equal(1, this._leases.Renewals(turn));
    }

    // The channel is full, so it drops the arrival of the turn, and the sweep claims the turn after the queue age.
    [Fact]
    public async Task TheSweepClaimsATurnWhoseArrivalTheFullChannelDropped()
    {
        for (var arrival = 0; arrival < 1024; arrival++)
        {
            this._queue.Enqueue(Guid.NewGuid());
        }

        var turn = this._leases.Queue();
        this._queue.Enqueue(turn);
        var delivered = new List<Guid>();
        while (this._queue.Reader.TryRead(out var arrival))
        {
            delivered.Add(arrival);
        }

        Assert.Equal(1024, delivered.Count);
        Assert.DoesNotContain(turn, delivered);
        await this.StartAsync();

        await this.AdvanceUntilAsync(() => this._runner.HasStarted(turn), TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { TimeSpan.FromSeconds(5) }, this._leases.ClaimNextAges.Distinct());
    }

    // A turn that waited less than the queue age belongs to the channel of the instance that received it, so the sweep
    // claims only the older turn. The fresh turn comes from an instance whose clock is an hour ahead, so it stays younger
    // than the queue age at every sweep of the test, whenever the first sweep runs, and its arrival through the channel
    // claims it.
    [Fact]
    public async Task TheSweepLeavesATurnThatWaitedLessThanTheQueueAgeToTheChannel()
    {
        await this.StartAsync();
        var old = this._leases.Queue();
        var fresh = this._leases.Queue(ahead: TimeSpan.FromHours(1));

        await this.AdvanceUntilAsync(() => this._runner.HasStarted(old), TimeSpan.FromSeconds(5));
        await this._leases.ClaimsReturnedAsync(2);

        Assert.True(this._leases.IsQueued(fresh));
        this._queue.Enqueue(fresh);
        await this._runner.StartedAsync(fresh);
    }

    // The lease of another instance expired. The sweep requeues the turn and, after the queue age, claims it in the next
    // generation, and the run continues the turn under the lease of this worker.
    [Fact]
    public async Task TheSweepRunsATurnWhoseLeaseExpiredAgainInTheNextGeneration()
    {
        await this.StartAsync();
        var turn = this._leases.RunElsewhere();
        this._leases.Expire(new ChatTurnExpiredLease(turn, Guid.NewGuid(), 1));

        await this.AdvanceUntilAsync(() => this._runner.HasStarted(turn, generation: 2), TimeSpan.FromSeconds(5));

        Assert.Equal(ChatTurnRequeueOutcome.Requeued, Assert.Single(this._leases.Requeued).Outcome);
        Assert.Equal(this._worker!.Owner, this._leases.Owner(turn));
    }

    // The worker claims for the freed slot after it processed the outcome of the run, so the second claim shows that the
    // worker kept the lease after the run ended.
    [Fact]
    public async Task TheRegistryCancelsARunningTurnAtOnce()
    {
        await this.StartAsync(slots: 1);
        var turn = this._leases.Queue();
        this._queue.Enqueue(turn);
        await this._runner.StartedAsync(turn);

        Assert.True(this._cancellations.Cancel(turn));

        Assert.Equal(Signal.Stop, await this._runner.EndedAsync(turn));
        await this._leases.ClaimsReturnedAsync(2);
        Assert.Empty(this._leases.Released);
    }

    [Fact]
    public async Task TheStopFlagOfARenewalCancelsTheTurn()
    {
        await this.StartAsync();
        var turn = this._leases.Queue();
        this._queue.Enqueue(turn);
        await this._runner.StartedAsync(turn);

        this._leases.RenewWith(turn, ChatTurnRenewal.StopFlagged);
        await this.AdvanceUntilAsync(() => this._runner.HasEnded(turn), TimeSpan.FromSeconds(3));

        Assert.Equal(Signal.Stop, await this._runner.EndedAsync(turn));
    }

    // A renewal that finds another owner or generation, or no row after the user deleted the conversation, reports the
    // lease as lost. The claim for the freed slot follows the processing of the outcome, so the worker did not hand the
    // turn back.
    [Fact]
    public async Task ARenewalThatFindsTheLeaseLostCancelsTheTurn()
    {
        await this.StartAsync(slots: 1);
        var turn = this._leases.Queue();
        this._queue.Enqueue(turn);
        await this._runner.StartedAsync(turn);

        this._leases.RenewWith(turn, ChatTurnRenewal.Lost);
        await this.AdvanceUntilAsync(() => this._runner.HasEnded(turn), TimeSpan.FromSeconds(3));

        Assert.Equal(Signal.LeaseLost, await this._runner.EndedAsync(turn));
        await this._leases.ClaimsReturnedAsync(2);
        Assert.Empty(this._leases.Released);
    }

    [Fact]
    public async Task ThreeFailedRenewalsInARowCancelTheTurnAsLost()
    {
        await this.StartAsync();
        var turn = this._leases.Queue();
        this._queue.Enqueue(turn);
        await this._runner.StartedAsync(turn);
        this._leases.FailRenewals(turn);

        await this.AdvanceUntilAsync(() => this._leases.Renewals(turn) >= 2, TimeSpan.FromSeconds(3));
        await Task.Delay(100);

        Assert.False(this._runner.HasEnded(turn));
        await this.AdvanceUntilAsync(() => this._runner.HasEnded(turn), TimeSpan.FromSeconds(3));
        Assert.Equal(Signal.LeaseLost, await this._runner.EndedAsync(turn));
        Assert.Equal(3, this._leases.Renewals(turn));
    }

    [Fact]
    public async Task OnShutdownTheWorkerHandsBackEveryLease()
    {
        await this.StartAsync();
        var first = this._leases.Queue();
        var second = this._leases.Queue();
        this._queue.Enqueue(first);
        this._queue.Enqueue(second);
        await this._runner.StartedAsync(first);
        await this._runner.StartedAsync(second);

        await this._worker!.StopAsync(CancellationToken.None);

        Assert.Equal(Signal.HostStopping, await this._runner.EndedAsync(first));
        Assert.Equal(Signal.HostStopping, await this._runner.EndedAsync(second));
        Assert.Equal(new[] { first, second }.Order(), this._leases.Released.Order());
        Assert.True(this._leases.IsQueued(first));
        Assert.True(this._leases.IsQueued(second));
        this._worker.Dispose();
        this._worker = null;
    }

    // The requeue after an expired lease counts apart from the hand-back of a planned stop, because only the first one shows
    // the loss of an instance.
    [Fact]
    public async Task ARequeueAndAHandBackCountWithTheirCause()
    {
        var sums = new ConcurrentDictionary<string, long>();
        var meter = $"chat-worker-{Guid.NewGuid():N}";
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, target) =>
            {
                if (instrument.Meter.Name == meter && instrument.Name == "meisterpropr_chat_turn_resumes_total")
                {
                    target.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => sums.AddOrUpdate($"{tags[0].Key}={tags[0].Value}", value, (_, sum) => sum + value));
        listener.Start();
        using var telemetry = new ChatTelemetry(meter);
        this._telemetry = telemetry;
        await this.StartAsync();
        var turn = this._leases.RunElsewhere();
        this._leases.Expire(new ChatTurnExpiredLease(turn, Guid.NewGuid(), 1));
        await this.AdvanceUntilAsync(() => this._runner.HasStarted(turn, generation: 2), TimeSpan.FromSeconds(5));
        Assert.Equal([new KeyValuePair<string, long>("cause=expired", 1)], sums);

        await this._worker!.StopAsync(CancellationToken.None);

        Assert.Equal((1, 1), (sums["cause=expired"], sums["cause=released"]));
        this._worker.Dispose();
        this._worker = null;
    }

    // The sweep claims queued turns that waited longer than the queue age, so a turn that no channel delivered still runs.
    // A lease that expired but changed meanwhile stays as it is.
    [Fact]
    public async Task TheSweepClaimsTurnsThatWaitedLongerThanTheQueueAge()
    {
        await this.StartAsync();
        var waiting = this._leases.Queue();
        var expired = new ChatTurnExpiredLease(Guid.NewGuid(), Guid.NewGuid(), 4);
        this._leases.Expire(expired);

        await this.AdvanceUntilAsync(() => this._runner.HasStarted(waiting), TimeSpan.FromSeconds(5));

        Assert.Equal((expired, ChatTurnRequeueOutcome.Unchanged), Assert.Single(this._leases.Requeued));
        Assert.Contains(TimeSpan.FromSeconds(5), this._leases.ClaimNextAges);
    }

    // The timers of the worker and the heartbeat start on other threads, so the clock advances in steps until the
    // condition holds; a step before a timer exists passes without effect.
    private async Task AdvanceUntilAsync(Func<bool> condition, TimeSpan step)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not hold in time.");
            this._time.Advance(step);
            await Task.Delay(20);
        }
    }

    private async Task StartAsync(int slots = 50)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatTurnRunner>(this._runner);
        this._worker = new ChatTurnWorker(
            this._queue,
            this._leases,
            this._cancellations,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ChatTurnOptions { MaxRunningTurnsPerInstance = slots }),
            this._time,
            this._logger,
            telemetry: this._telemetry);
        await this._worker.StartAsync(CancellationToken.None);
    }

    private enum Signal
    {
        Completed,
        Stop,
        LeaseLost,
        HostStopping,
    }

    // Runs each turn until the test completes it or a signal of the run fires, and reports the outcome that the runner
    // reports for that signal. Each claim of a turn is a run of its own, told apart by the generation of its lease.
    private sealed class ScriptedRunner : IChatTurnRunner
    {
        private readonly ConcurrentDictionary<(Guid, long), TaskCompletionSource> _completions = new();
        private readonly ConcurrentDictionary<(Guid, long), TaskCompletionSource<Signal>> _ended = new();
        private readonly ConcurrentDictionary<(Guid, long), TaskCompletionSource> _started = new();
        private int _concurrent;
        private int _maxConcurrent;

        public int MaxConcurrent => Volatile.Read(ref this._maxConcurrent);

        public async Task<ChatTurnRunOutcome> RunAsync(ChatTurnClaim claim, ChatTurnRunSignals signals)
        {
            var run = (claim.TurnId, claim.Lease.Generation);
            var running = Interlocked.Increment(ref this._concurrent);
            InterlockedMax(ref this._maxConcurrent, running);
            Get(this._started, run).TrySetResult();
            try
            {
                var completed = Get(this._completions, run).Task;
                var signal = await Task.WhenAny(
                        completed.ContinueWith(_ => Signal.Completed, TaskScheduler.Default),
                        WhenCancelled(signals.StopRequested, Signal.Stop),
                        WhenCancelled(signals.LeaseLost, Signal.LeaseLost),
                        WhenCancelled(signals.HostStopping, Signal.HostStopping))
                    .Unwrap();
                Get(this._ended, run).TrySetResult(signal);
                return signal switch
                {
                    Signal.LeaseLost => ChatTurnRunOutcome.LeaseLost,
                    Signal.HostStopping => ChatTurnRunOutcome.Interrupted,
                    _ => ChatTurnRunOutcome.Ended,
                };
            }
            finally
            {
                Interlocked.Decrement(ref this._concurrent);
            }
        }

        public void Complete(Guid turnId, long generation = 1) => Get(this._completions, (turnId, generation)).TrySetResult();

        public Task StartedAsync(Guid turnId, long generation = 1) => Get(this._started, (turnId, generation)).Task.WaitAsync(Wait);

        public Task<Signal> EndedAsync(Guid turnId, long generation = 1) => Get(this._ended, (turnId, generation)).Task.WaitAsync(Wait);

        public bool HasEnded(Guid turnId, long generation = 1) => Get(this._ended, (turnId, generation)).Task.IsCompleted;

        public bool HasStarted(Guid turnId, long generation = 1) => Get(this._started, (turnId, generation)).Task.IsCompleted;

        private static TaskCompletionSource Get(ConcurrentDictionary<(Guid, long), TaskCompletionSource> sources, (Guid, long) run) =>
            sources.GetOrAdd(run, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        private static TaskCompletionSource<Signal> Get(ConcurrentDictionary<(Guid, long), TaskCompletionSource<Signal>> sources, (Guid, long) run) =>
            sources.GetOrAdd(run, _ => new TaskCompletionSource<Signal>(TaskCreationOptions.RunContinuationsAsynchronously));

        private static Task<Signal> WhenCancelled(CancellationToken token, Signal signal)
        {
            var source = new TaskCompletionSource<Signal>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => source.TrySetResult(signal));
            return source.Task;
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }

    // A claim that the test holds until it releases it, to stop the worker or to store a turn while the claim is in flight.
    private sealed class ClaimHold
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource EnteredSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => this.EnteredSource.Task;

        public Task Released => this._released.Task;

        public void Release() => this._released.TrySetResult();
    }

    // Signals when the worker reports, on its stop, that it waits for runs or claims, and when it reports a turn that
    // arrived while every slot was busy.
    private sealed class SignalLogger : ILogger<ChatTurnWorker>
    {
        private readonly TaskCompletionSource _pendingWork = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _arrivalWithoutSlot = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WhenPendingWork() => this._pendingWork.Task;

        // Signals the next report after the call.
        public Task WhenArrivalWithoutSlot()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref this._arrivalWithoutSlot, source);
            return source.Task;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                return;
            }

            if (values.Any(value => value.Key == "PendingWork" && value.Value is int count && count > 0))
            {
                this._pendingWork.TrySetResult();
            }

            if (eventId.Name == "LogArrivalWithoutSlot")
            {
                Volatile.Read(ref this._arrivalWithoutSlot).TrySetResult();
            }
        }
    }

    // The leases of the turns in memory. The queue holds the time at which each turn was queued, on the clock of the test,
    // and a claim takes the oldest queued turn that waited for the queue age, in the next generation of the turn.
    private sealed class MemoryLeaseStore(TimeProvider time) : IChatTurnLeaseStore
    {
        private readonly List<(int Count, TaskCompletionSource Source)> _claimWaiters = [];
        private readonly ConcurrentDictionary<Guid, bool> _failing = new();
        private readonly Lock _gate = new();
        private readonly Dictionary<Guid, long> _generations = [];
        private readonly ConcurrentDictionary<Guid, bool> _hanging = new();
        private readonly List<ChatTurnExpiredLease> _expired = [];
        private readonly List<(Guid TurnId, DateTimeOffset QueuedAt)> _queued = [];
        private readonly ConcurrentDictionary<Guid, int> _renewalCounts = new();
        private readonly ConcurrentDictionary<Guid, ChatTurnRenewal> _renewals = new();
        private readonly Dictionary<Guid, ChatTurnLease> _running = [];
        private int _claimsReturned;
        private ClaimHold? _hold;
        private ClaimHold? _holdAfterQuery;

        public ConcurrentQueue<Guid> Released { get; } = new();

        public ConcurrentQueue<(ChatTurnExpiredLease Lease, ChatTurnRequeueOutcome Outcome)> Requeued { get; } = new();

        public ConcurrentQueue<TimeSpan> ClaimNextAges { get; } = new();

        public int ClaimsReturned
        {
            get
            {
                lock (this._gate)
                {
                    return this._claimsReturned;
                }
            }
        }

        // A turn queued now, or at a time ahead of the clock of the test, as by an instance whose clock is ahead.
        public Guid Queue(TimeSpan ahead = default)
        {
            var turnId = Guid.NewGuid();
            lock (this._gate)
            {
                this.Enqueue(turnId, time.GetUtcNow() + ahead);
            }

            return turnId;
        }

        // A turn that a worker of another instance runs in the first generation.
        public Guid RunElsewhere()
        {
            var turnId = Guid.NewGuid();
            lock (this._gate)
            {
                this._generations[turnId] = 1;
                this._running[turnId] = new ChatTurnLease(turnId, Guid.NewGuid(), "other:1", 1, time.GetUtcNow().AddSeconds(30));
            }

            return turnId;
        }

        // The sweep of another instance moves the running turn back to the queue after the expiry of its lease.
        public void RequeueRunning(Guid turnId)
        {
            lock (this._gate)
            {
                Assert.True(this._running.Remove(turnId));
                this.Enqueue(turnId, time.GetUtcNow());
            }
        }

        public bool IsQueued(Guid turnId)
        {
            lock (this._gate)
            {
                return this._queued.Exists(queued => queued.TurnId == turnId);
            }
        }

        public string? Owner(Guid turnId)
        {
            lock (this._gate)
            {
                return this._running.TryGetValue(turnId, out var lease) ? lease.Owner : null;
            }
        }

        // Holds the next claim before its query, or after its query and before it returns the result.
        public ClaimHold HoldNextClaim(bool afterTheQuery = false)
        {
            var hold = new ClaimHold();
            if (afterTheQuery)
            {
                this._holdAfterQuery = hold;
            }
            else
            {
                this._hold = hold;
            }

            return hold;
        }

        public Task ClaimsReturnedAsync(int count)
        {
            lock (this._gate)
            {
                if (this._claimsReturned >= count)
                {
                    return Task.CompletedTask;
                }

                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                this._claimWaiters.Add((count, source));
                return source.Task.WaitAsync(Wait);
            }
        }

        public void RenewWith(Guid turnId, ChatTurnRenewal renewal) => this._renewals[turnId] = renewal;

        public void FailRenewals(Guid turnId) => this._failing[turnId] = true;

        public void HangRenewals(Guid turnId) => this._hanging[turnId] = true;

        public void Expire(ChatTurnExpiredLease lease)
        {
            lock (this._gate)
            {
                this._expired.Add(lease);
            }
        }

        public int Renewals(Guid turnId) => this._renewalCounts.GetValueOrDefault(turnId);

        // A held claim waits for its release. The claim is applied before the cancellation token is read, as in the
        // database, where a cancellation that arrives after the update loses only the answer of the update.
        public async Task<ChatTurnClaim?> TryClaimNextAsync(
            string owner,
            TimeSpan leaseDuration,
            TimeSpan minimumQueueAge,
            CancellationToken ct = default)
        {
            this.ClaimNextAges.Enqueue(minimumQueueAge);
            if (Interlocked.Exchange(ref this._hold, null) is { } hold)
            {
                hold.EnteredSource.TrySetResult();
                await hold.Released;
            }

            ChatTurnClaim? claim = null;
            lock (this._gate)
            {
                var now = time.GetUtcNow();
                var index = this._queued.FindIndex(queued => minimumQueueAge <= TimeSpan.Zero || queued.QueuedAt <= now - minimumQueueAge);
                if (index >= 0)
                {
                    var turnId = this._queued[index].TurnId;
                    this._queued.RemoveAt(index);
                    claim = this.Claim(turnId, owner);
                }
            }

            if (Interlocked.Exchange(ref this._holdAfterQuery, null) is { } after)
            {
                after.EnteredSource.TrySetResult();
                await after.Released;
            }

            lock (this._gate)
            {
                this._claimsReturned++;
                foreach (var waiter in this._claimWaiters.Where(waiter => waiter.Count <= this._claimsReturned).ToList())
                {
                    this._claimWaiters.Remove(waiter);
                    waiter.Source.TrySetResult();
                }
            }

            ct.ThrowIfCancellationRequested();
            return claim;
        }

        // A hanging renewal does not return, also when its token is cancelled, as a call that waits for a database that
        // does not answer.
        public Task<ChatTurnRenewal> TryRenewAsync(ChatTurnLease lease, TimeSpan leaseDuration, CancellationToken ct = default)
        {
            this._renewalCounts.AddOrUpdate(lease.TurnId, 1, (_, count) => count + 1);
            if (this._hanging.ContainsKey(lease.TurnId))
            {
                return new TaskCompletionSource<ChatTurnRenewal>().Task;
            }

            if (this._failing.ContainsKey(lease.TurnId))
            {
                throw new InvalidOperationException("The database is not reachable.");
            }

            return Task.FromResult(this._renewals.GetValueOrDefault(lease.TurnId, ChatTurnRenewal.Kept));
        }

        public Task<bool> TryReleaseAsync(ChatTurnLease lease, CancellationToken ct = default)
        {
            lock (this._gate)
            {
                if (!this._running.TryGetValue(lease.TurnId, out var current) || current.Generation != lease.Generation)
                {
                    return Task.FromResult(false);
                }

                this._running.Remove(lease.TurnId);
                this.Enqueue(lease.TurnId, time.GetUtcNow());
            }

            this.Released.Enqueue(lease.TurnId);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatTurnExpiredLease>> ListExpiredAsync(CancellationToken ct = default)
        {
            lock (this._gate)
            {
                IReadOnlyList<ChatTurnExpiredLease> expired = [.. this._expired];
                this._expired.Clear();
                return Task.FromResult(expired);
            }
        }

        public Task<ChatTurnRequeueOutcome> TryRequeueExpiredAsync(ChatTurnExpiredLease lease, int maxInstanceLosses, CancellationToken ct = default)
        {
            var outcome = ChatTurnRequeueOutcome.Unchanged;
            lock (this._gate)
            {
                if (this._running.TryGetValue(lease.TurnId, out var current) && current.Generation == lease.Generation)
                {
                    this._running.Remove(lease.TurnId);
                    this.Enqueue(lease.TurnId, time.GetUtcNow());
                    outcome = ChatTurnRequeueOutcome.Requeued;
                }
            }

            this.Requeued.Enqueue((lease, outcome));
            return Task.FromResult(outcome);
        }

        // Keeps the queue in the order of the queue times, and turns with the same time in the order of their arrival.
        private void Enqueue(Guid turnId, DateTimeOffset queuedAt) =>
            this._queued.Insert(this._queued.FindLastIndex(queued => queued.QueuedAt <= queuedAt) + 1, (turnId, queuedAt));

        private ChatTurnClaim Claim(Guid turnId, string owner)
        {
            var generation = this._generations.GetValueOrDefault(turnId) + 1;
            this._generations[turnId] = generation;
            var lease = new ChatTurnLease(turnId, Guid.NewGuid(), owner, generation, time.GetUtcNow().AddSeconds(30));
            this._running[turnId] = lease;
            return new ChatTurnClaim(
                lease,
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                new ChatModelReference(Guid.NewGuid(), Guid.NewGuid()),
                null,
                0,
                null,
                false,
                time.GetUtcNow(),
                time.GetUtcNow(),
                ChatTurnTotals.None);
        }
    }
}
