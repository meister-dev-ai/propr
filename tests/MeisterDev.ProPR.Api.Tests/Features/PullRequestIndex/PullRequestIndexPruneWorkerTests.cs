// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestIndex;

public sealed class PullRequestIndexPruneWorkerTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task PruneOnce_RemovesWhatIsOlderThanTheHistory()
    {
        var store = Substitute.For<IPullRequestIndexStore>();
        store.PruneAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(3);
        var worker = this.Worker(store, new PullRequestIndexOptions { History = TimeSpan.FromDays(10) });

        Assert.Equal(3, await worker.PruneOnceAsync(default));

        var now = this._clock.GetUtcNow();
        await store.Received(1).PruneAsync(now.AddDays(-10), now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Worker_PrunesWhenTheHostStarts_AndAfterEachInterval_AlsoAfterAFailedRun()
    {
        var store = Substitute.For<IPullRequestIndexStore>();
        var runs = 0;
        var secondRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.PruneAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref runs) == 1)
                {
                    throw new InvalidOperationException("The database is not reachable.");
                }

                secondRun.TrySetResult();
                return Task.FromResult(0);
            });
        var worker = this.Worker(store, new PullRequestIndexOptions { PruneInterval = TimeSpan.FromMinutes(30) });

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref runs) == 1);

            // The failed run is not repeated before the interval has passed.
            this._clock.Advance(TimeSpan.FromMinutes(29));
            await Task.Delay(200);
            Assert.Equal(1, Volatile.Read(ref runs));
            Assert.False(secondRun.Task.IsCompleted);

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

    private PullRequestIndexPruneWorker Worker(IPullRequestIndexStore store, PullRequestIndexOptions options)
    {
        var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        return new PullRequestIndexPruneWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options),
            this._clock,
            NullLogger<PullRequestIndexPruneWorker>.Instance);
    }
}
