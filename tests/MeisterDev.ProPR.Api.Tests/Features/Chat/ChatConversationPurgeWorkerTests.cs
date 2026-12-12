// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

public sealed class ChatConversationPurgeWorkerTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));

    // The worker passes the installation period, and the store applies the period of each tenant that sets one.
    [Fact]
    public async Task PurgeOnce_PassesTheCurrentTimeAndTheRetentionPeriodOfTheInstallation()
    {
        var store = Substitute.For<IChatConversationStore>();
        store.PurgeExpiredAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(4);
        var worker = this.Worker(store, retentionDays: 14);

        Assert.Equal(4, await worker.PurgeOnceAsync(default));

        await store.Received(1).PurgeExpiredAsync(this._clock.GetUtcNow(), 14, Arg.Any<CancellationToken>());
    }

    // The events of a turn become eligible for deletion when the retention of events has passed since the end of the
    // turn, so the cutoff is the current time minus that retention.
    [Fact]
    public async Task PurgeEventsOnce_DeletesTheEventsOfTurnsThatEndedBeforeTheRetentionOfEvents()
    {
        var turns = Substitute.For<IChatTurnStore>();
        turns.PurgeEventsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(7);
        var worker = this.Worker(null, retentionDays: 30, turns, new ChatTurnOptions { EventRetention = TimeSpan.FromMinutes(20) });

        Assert.Equal(7, await worker.PurgeEventsOnceAsync(default));

        await turns.Received(1).PurgeEventsAsync(this._clock.GetUtcNow() - TimeSpan.FromMinutes(20), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PurgeEventsOnce_WithoutADatabaseDeletesNothing()
    {
        Assert.Equal(0, await this.Worker(null, retentionDays: 30).PurgeEventsOnceAsync(default));
    }

    [Fact]
    public async Task PurgeOnce_WithoutADatabaseDeletesNothing()
    {
        Assert.Equal(0, await this.Worker(null, retentionDays: 30).PurgeOnceAsync(default));
    }

    [Fact]
    public async Task Worker_PurgesWhenTheHostStarts_AndAfterEachIntervalOfFiveMinutes_AlsoAfterAFailedRun()
    {
        var store = Substitute.For<IChatConversationStore>();
        var runs = 0;
        var secondRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.PurgeExpiredAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref runs) == 1)
                {
                    throw new InvalidOperationException("The database is not reachable.");
                }

                secondRun.TrySetResult();
                return Task.FromResult(0);
            });
        var worker = this.Worker(store, retentionDays: 30);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref runs) == 1);
            this._clock.Advance(TimeSpan.FromMinutes(4));
            await Task.Delay(200);
            Assert.Equal(1, Volatile.Read(ref runs));

            this._clock.Advance(TimeSpan.FromMinutes(1));
            await secondRun.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(2, Volatile.Read(ref runs));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The worker did not run in time.");
            await Task.Delay(10);
        }
    }

    private ChatConversationPurgeWorker Worker(
        IChatConversationStore? store,
        int retentionDays,
        IChatTurnStore? turns = null,
        ChatTurnOptions? turnOptions = null)
    {
        var services = new ServiceCollection();
        if (store is not null)
        {
            services.AddSingleton(store);
        }

        if (turns is not null)
        {
            services.AddSingleton(turns);
        }

        return new ChatConversationPurgeWorker(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ChatInstallationOptions { RetentionDays = retentionDays }),
            Options.Create(turnOptions ?? new ChatTurnOptions()),
            this._clock,
            NullLogger<ChatConversationPurgeWorker>.Instance);
    }
}
