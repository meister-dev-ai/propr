// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.Ai.Providers.Resilience;
using MeisterDev.ProPR.Api.Telemetry;
using MeisterDev.ProPR.Api.Workers;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Workers;

public class ReviewJobWorkerTests
{
    private static IOptions<WorkerOptions> CreateWorkerOptions(
        int pollIntervalMilliseconds = 25,
        int maxConcurrentReviewJobs = 4,
        int? retiredStuckJobTimeoutMinutes = null)
    {
        return Options.Create(
            new WorkerOptions
            {
                PollIntervalMilliseconds = pollIntervalMilliseconds,
                MaxConcurrentReviewJobs = maxConcurrentReviewJobs,
                RetiredStuckJobTimeoutMinutes = retiredStuckJobTimeoutMinutes,
            });
    }

    private static IOptions<ReviewLeaseOptions> CreateLeaseOptions()
    {
        return Options.Create(new ReviewLeaseOptions());
    }

    private static ReviewJob CreateJob(int prId = 1)
    {
        return new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", prId, 1);
    }

    /// <summary>
    ///     A lease store that offers the supplied jobs as claim candidates and grants each exactly once,
    ///     which the database does: a second claim of the same job finds it no longer pending. The
    ///     capped claim counts the grants it has made against the cap it is given, as the database counts
    ///     executing jobs across every host.
    /// </summary>
    private static IReviewJobLeaseStore CreateLeaseStore(params ReviewJob[] candidates)
    {
        var store = Substitute.For<IReviewJobLeaseStore>();
        var granted = new HashSet<Guid>();

        store.GetClaimCandidatesAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<ReviewJob>>(call.ArgAt<DateTimeOffset?>(1) is null ? candidates : []));

        store.TryClaimAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Claim(call.ArgAt<Guid>(0), call.ArgAt<string>(1))));

        store.TryClaimWithinProcessingCapAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (granted)
                {
                    var cap = call.ArgAt<int>(3);
                    if (granted.Count >= cap)
                    {
                        return Task.FromResult(ReviewJobCappedClaim.AtCapacity(cap, granted.Count));
                    }
                }

                var lease = Claim(call.ArgAt<Guid>(0), call.ArgAt<string>(1));
                return Task.FromResult(lease is null ? ReviewJobCappedClaim.NotClaimable : ReviewJobCappedClaim.Granted(lease));
            });

        store.TryRenewAsync(Arg.Any<ReviewJobLease>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewJobLeaseRenewal(true, DateTimeOffset.UtcNow.AddMinutes(2)));

        return store;

        ReviewJobLease? Claim(Guid jobId, string owner)
        {
            lock (granted)
            {
                if (!granted.Add(jobId))
                {
                    return null;
                }
            }

            return new ReviewJobLease(jobId, owner, 1, DateTimeOffset.UtcNow.AddMinutes(2));
        }
    }

    private static ReviewJobMetrics CreateMetrics()
    {
        return new ReviewJobMetrics(Substitute.For<IServiceScopeFactory>());
    }

    private static IReviewJobCancellationRegistry CreateCancellationRegistry()
    {
        return new ReviewJobCancellationRegistry();
    }

    private static IServiceScopeFactory CreateScopeFactory(IReviewJobExecutionStore? repo = null)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();

        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);

        var effectiveRepo = repo ?? Substitute.For<IReviewJobExecutionStore>();
        var leaseStore = CreateLeaseStore();
        serviceProvider.GetService(typeof(IReviewJobExecutionStore)).Returns(effectiveRepo);
        serviceProvider.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        serviceProvider.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        return scopeFactory;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10, CancellationToken.None);
        }

        Assert.True(condition(), failureMessage);
    }

    [Fact]
    public async Task IsRunning_AfterStart_BecomesTrue()
    {
        var scopeFactory = CreateScopeFactory();
        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);

        using var cts = new CancellationTokenSource();

        var workerTask = worker.StartAsync(cts.Token);
        await WaitUntilAsync(
            () => worker.IsRunning,
            TimeSpan.FromSeconds(1),
            "Worker never entered the running state.");

        Assert.True(worker.IsRunning);

        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch
        {
        }

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void IsRunning_BeforeStart_IsFalse()
    {
        var scopeFactory = CreateScopeFactory();
        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);

        Assert.False(worker.IsRunning);
    }

    // Run once with the Budgeting capability available and once without it: a cap configured while the
    // installation was licensed goes on protecting it from spend after the license lapsed, so admission holds
    // the job either way.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_HoldsPendingJob_WhenABudgetCapIsAlreadyReached(bool budgetingAvailable)
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(202);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = CreateLeaseStore(job);
        repo.SetBudgetHeldAsync(
                job.Id, Arg.Any<BudgetScopeKind>(), Arg.Any<BudgetCapKind>(), Arg.Any<decimal>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                held.TrySetResult();
                return Task.CompletedTask;
            });

        // Client month-to-date spend already at the soft cap, so the new job must be held rather than started.
        var capsProvider = Substitute.For<IBudgetCapsProvider>();
        capsProvider.GetCapsAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(new BudgetCaps(80m, 100m, null, null, null, null));
        var accumulator = Substitute.For<IReviewSpendAccumulator>();
        accumulator.GetBaselineAsync(
                Arg.Is<ReviewSpendSubject>(subject => subject.UnitOfWorkId == job.Id),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>())
            .Returns(new ReviewSpendBaseline(new ReviewScopeSpend(80m, false), ReviewScopeSpend.None, ReviewScopeSpend.None, ReviewScopeSpend.None));

        // The held transition also emits a budget event for a downstream alerting capability.
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventPublisher = Substitute.For<IBudgetEventPublisher>();
        eventPublisher.PublishAsync(Arg.Any<BudgetEventNotification>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published.TrySetResult();
                return Task.CompletedTask;
            });

        // Only the Budgeting capability varies. No concurrency ceiling is resolved in either case, so the two
        // cases differ on the admission decision alone.
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(PremiumCapabilityKey.Budgeting, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(budgetingAvailable));

        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(ILicensingCapabilityService)).Returns(licensing);
        sp.GetService(typeof(IBudgetCapsProvider)).Returns(capsProvider);
        sp.GetService(typeof(IReviewSpendAccumulator)).Returns(accumulator);
        sp.GetService(typeof(IBudgetEventPublisher)).Returns(eventPublisher);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        _ = worker.StartAsync(cts.Token);
        await Task.WhenAll(held.Task, published.Task).WaitAsync(TimeSpan.FromSeconds(2));

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        await repo.Received().SetBudgetHeldAsync(job.Id, BudgetScopeKind.ClientMonthly, BudgetCapKind.Soft, 80m, 80m, Arg.Any<CancellationToken>());
        await leaseStore.DidNotReceive()
            .TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await eventPublisher.Received().PublishAsync(
            Arg.Is<BudgetEventNotification>(n =>
                n.EventType == BudgetEventType.SoftCapReached &&
                n.Scope == BudgetScopeKind.ClientMonthly &&
                n.ClientId == job.ClientId &&
                n.JobId == job.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Worker_HoldsPendingJob_WithTheTenantScope_WhenOnlyTheTenantCapIsReached()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(203);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = CreateLeaseStore(job);
        repo.SetBudgetHeldAsync(
                job.Id, Arg.Any<BudgetScopeKind>(), Arg.Any<BudgetCapKind>(), Arg.Any<decimal>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                held.TrySetResult();
                return Task.CompletedTask;
            });

        // The client is well under its own caps; the tenant's aggregate spend has reached the tenant hard cap.
        var capsProvider = Substitute.For<IBudgetCapsProvider>();
        capsProvider.GetCapsAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(new BudgetCaps(80m, 100m, null, null, null, null, 4_000m, 5_000m));
        var accumulator = Substitute.For<IReviewSpendAccumulator>();
        accumulator.GetBaselineAsync(
                Arg.Is<ReviewSpendSubject>(subject => subject.UnitOfWorkId == job.Id),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new ReviewSpendBaseline(new ReviewScopeSpend(10m, false), ReviewScopeSpend.None, ReviewScopeSpend.None, new ReviewScopeSpend(5_000m, false)));

        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventPublisher = Substitute.For<IBudgetEventPublisher>();
        eventPublisher.PublishAsync(Arg.Any<BudgetEventNotification>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published.TrySetResult();
                return Task.CompletedTask;
            });

        // Enforcement does not depend on the capability: only setting a cap does.
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(PremiumCapabilityKey.Budgeting, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(ILicensingCapabilityService)).Returns(licensing);
        sp.GetService(typeof(IBudgetCapsProvider)).Returns(capsProvider);
        sp.GetService(typeof(IReviewSpendAccumulator)).Returns(accumulator);
        sp.GetService(typeof(IBudgetEventPublisher)).Returns(eventPublisher);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        _ = worker.StartAsync(cts.Token);
        await Task.WhenAll(held.Task, published.Task).WaitAsync(TimeSpan.FromSeconds(2));

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        await repo.Received().SetBudgetHeldAsync(job.Id, BudgetScopeKind.TenantMonthly, BudgetCapKind.Hard, 5_000m, 5_000m, Arg.Any<CancellationToken>());
        await leaseStore.DidNotReceive()
            .TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await eventPublisher.Received().PublishAsync(
            Arg.Is<BudgetEventNotification>(n =>
                n.EventType == BudgetEventType.HardCapReached &&
                n.Scope == BudgetScopeKind.TenantMonthly &&
                n.ClientId == job.ClientId &&
                n.JobId == job.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Worker_HoldsPendingJob_WhenThePullRequestReachedItsHourlyReviewLimit()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(204);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = CreateLeaseStore(job);
        repo.SetAdmissionHeldAsync(job.Id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                held.TrySetResult();
                return Task.CompletedTask;
            });
        // Four reviews in the window, the oldest of them 59 minutes ago, so the hold lasts the minute left of
        // that review's hour.
        var oldestSubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-59);
        repo.GetSubmissionWindowAsync(
                job.ClientId,
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                Arg.Any<DateTimeOffset>(),
                job.Id,
                Arg.Any<CancellationToken>())
            .Returns(new ReviewSubmissionWindow(4, oldestSubmittedAt));

        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewAdmissionPolicyAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(new ReviewAdmissionPolicy(MaxReviewsPerPullRequestPerHour: 4));

        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IClientRegistry)).Returns(clientRegistry);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        _ = worker.StartAsync(cts.Token);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        // The hold lasts until the oldest review in the window leaves it, so a hold computed from any other
        // instant releases the job too early or keeps it waiting past the limit it was measured against.
        var expectedHeldUntil = oldestSubmittedAt.AddHours(1);
        await repo.Received().SetAdmissionHeldAsync(
            job.Id,
            Arg.Is<DateTimeOffset>(heldUntil => (heldUntil - expectedHeldUntil).Duration() < TimeSpan.FromSeconds(1)),
            Arg.Any<CancellationToken>());
        await leaseStore.DidNotReceive()
            .TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    // A database outage while the hold is written must not end the background service: the job stays pending
    // and is weighed again on the next tick, and every other pending job goes on being processed.
    [Fact]
    public async Task Worker_KeepsRunning_WhenWritingTheAdmissionHoldFails()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(206);
        var attemptedTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var leaseStore = CreateLeaseStore(job);
        repo.SetAdmissionHeldAsync(job.Id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref attempts) >= 2)
                {
                    attemptedTwice.TrySetResult();
                }

                return Task.FromException(new InvalidOperationException("the job table is unreachable"));
            });
        repo.GetSubmissionWindowAsync(
                job.ClientId,
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                Arg.Any<DateTimeOffset>(),
                job.Id,
                Arg.Any<CancellationToken>())
            .Returns(new ReviewSubmissionWindow(4, DateTimeOffset.UtcNow.AddMinutes(-59)));

        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewAdmissionPolicyAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(new ReviewAdmissionPolicy(MaxReviewsPerPullRequestPerHour: 4));

        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IClientRegistry)).Returns(clientRegistry);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        _ = worker.StartAsync(cts.Token);

        // A second attempt is a second tick, so the loop the first failure ran inside is still going.
        await attemptedTwice.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(worker.IsRunning);

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        // The job was neither held nor started, so it is still pending for a later tick.
        await leaseStore.DidNotReceive()
            .TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    // The host stops when an exception leaves the worker loop, so a database that refuses connections for a while
    // must not end the API with the worker. The worker waits after each failed cycle and claims the job once the
    // database answers again. The poll interval of one minute shows that the next cycle starts when the wait after a
    // failure ends, one and then two seconds, and not at the next tick of the timer.
    [Fact]
    public async Task Worker_KeepsRunning_AndClaimsTheJob_AfterTheCandidateReadFailedTwice()
    {
        var job = CreateJob(207);
        var leaseStore = CreateLeaseStore();
        var reads = 0;
        leaseStore.GetClaimCandidatesAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (Interlocked.Increment(ref reads) <= 2)
                {
                    return Task.FromException<IReadOnlyList<ReviewJob>>(new Npgsql.NpgsqlException("The connection to the database timed out."));
                }

                return Task.FromResult<IReadOnlyList<ReviewJob>>(call.ArgAt<DateTimeOffset?>(1) is null ? [job] : []);
            });

        var worker = CreateWorkerWith(leaseStore, Substitute.For<IReviewJobExecutionStore>(), pollIntervalMilliseconds: 60_000);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        _ = worker.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(Claimed, TimeSpan.FromSeconds(20), "The worker never claimed the job after the database answered again.");

            Assert.True(worker.IsRunning);
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await cts.CancelAsync();
            await worker.StopAsync(CancellationToken.None);
        }

        bool Claimed() => leaseStore.ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Any(name => name is nameof(IReviewJobLeaseStore.TryClaimAsync) or nameof(IReviewJobLeaseStore.TryClaimWithinProcessingCapAsync));
    }

    // A command timeout raises an OperationCanceledException although the host is not stopping. The worker treats it
    // as a failed cycle, not as the end of the loop.
    [Fact]
    public async Task Worker_KeepsRunning_WhenACommandTimeoutCancelsTheHoldRelease()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var releases = 0;
        var releasedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.ReleaseDueAdmissionHoldsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref releases) == 1)
                {
                    return Task.FromException<int>(new OperationCanceledException("The command timed out."));
                }

                releasedAgain.TrySetResult();
                return Task.FromResult(0);
            });

        var worker = CreateWorkerWith(CreateLeaseStore(), repo);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        _ = worker.StartAsync(cts.Token);
        try
        {
            await releasedAgain.Task.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(worker.IsRunning);
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await cts.CancelAsync();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(6, 32)]
    [InlineData(7, 60)]
    [InlineData(50, 60)]
    public void DelayAfterFailedCycles_DoublesFromOneSecond_UpToOneMinute(int consecutiveFailedCycles, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ReviewJobWorker.DelayAfterFailedCycles(consecutiveFailedCycles));
    }

    private static ReviewJobWorker CreateWorkerWith(
        IReviewJobLeaseStore leaseStore,
        IReviewJobExecutionStore repo,
        int pollIntervalMilliseconds = 25)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        return new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(pollIntervalMilliseconds), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, Substitute.For<ILogger<ReviewJobWorker>>());
    }

    [Fact]
    public async Task Worker_ReturnsJobsWhoseHoldHasPassed_ToTheQueueAtTheStartOfEachTick()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(205);
        var releasedTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The order the calls arrive in. A release that ran after the candidates were claimed would leave a job
        // whose window had passed sitting behind the very tick that was meant to pick it up.
        var calls = new List<string>();
        var releases = 0;
        var holdReleased = false;
        var leaseStore = CreateLeaseStore(job);
        leaseStore.GetClaimCandidatesAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                bool queued;
                lock (calls)
                {
                    calls.Add("claim-candidates");
                    queued = holdReleased;
                }

                // The held job is not a candidate until the release put it back on the queue, as the database
                // has it: the candidate query reads pending rows, and a hold is not one.
                return Task.FromResult<IReadOnlyList<ReviewJob>>(queued && call.ArgAt<DateTimeOffset?>(1) is null ? [job] : []);
            });
        repo.ReleaseDueAdmissionHoldsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lock (calls)
                {
                    calls.Add("release-holds");
                    holdReleased = true;
                    releases++;
                    if (releases >= 2)
                    {
                        releasedTwice.TrySetResult();
                    }
                }

                return Task.FromResult(1);
            });

        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);
        // Two ticks on a loaded machine take longer than the single tick the other tests here wait for.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        _ = worker.StartAsync(cts.Token);
        await releasedTwice.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        // The released job reached the queue, so the claim that followed the release took it.
        await leaseStore.Received().TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());

        List<string> observed;
        lock (calls)
        {
            observed = [.. calls];
        }

        // A tick that had already begun when the cancellation arrived releases once more, so the count is a
        // floor and not an exact number.
        var observedReleases = observed.Count(call => call == "release-holds");
        Assert.True(observedReleases >= 2, "The worker released due holds fewer than twice.");

        // Each tick releases once and then claims, so two releases in a row is a loop releasing without doing
        // the work each release is for. Counting releases against claims would fail a healthy loop instead,
        // because one tick claims several windows.
        Assert.DoesNotContain(
            observed.Zip(observed.Skip(1)),
            pair => pair.First == "release-holds" && pair.Second == "release-holds");

        // Every tick opens with the release, so a job whose window passed is a candidate on that same tick.
        var firstRelease = observed.IndexOf("release-holds");
        var firstClaim = observed.IndexOf("claim-candidates");
        var secondRelease = observed.IndexOf("release-holds", firstRelease + 1);

        Assert.Equal(0, firstRelease);
        Assert.True(firstClaim > firstRelease, "The first tick claimed candidates before releasing due holds.");
        Assert.True(secondRelease > firstClaim, "The second tick did not release due holds again.");
    }

    // A window the fleet skip emptied completely used to end the cycle, so a tenant with no runner whose job
    // sat behind another tenant's runner-backed backlog was not considered at all until that backlog drained
    // below the window size.
    [Fact]
    public async Task AWindowFullOfRunnerReservedJobs_DoesNotStarveTheTenantBehindIt()
    {
        var runnerClient = Guid.NewGuid();
        var reservedJobs = Enumerable.Range(0, 3)
            .Select(i => new ReviewJob(Guid.NewGuid(), runnerClient, "https://dev.azure.com/org", "proj", "repo", 300 + i, 1))
            .ToArray();
        var starvedJob = CreateJob(400);

        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = Substitute.For<IReviewJobLeaseStore>();
        leaseStore.GetClaimCandidatesAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<ReviewJob>>(call.ArgAt<DateTimeOffset?>(1) is null ? reservedJobs : [starvedJob]));
        leaseStore.TryClaimAsync(starvedJob.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewJobLease(starvedJob.Id, "host", 1, DateTimeOffset.UtcNow.AddMinutes(2)));
        leaseStore.When(store => store.TryClaimAsync(starvedJob.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()))
            .Do(_ => claimed.TrySetResult());
        leaseStore.TryRenewAsync(Arg.Any<ReviewJobLease>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewJobLeaseRenewal(true, DateTimeOffset.UtcNow.AddMinutes(2)));

        var fleetMonitor = Substitute.For<IRunnerFleetMonitor>();
        fleetMonitor.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new RunnerFleetStatus(ReviewExecutionMode.RunnersOnly, 1, null, new HashSet<Guid> { runnerClient }));

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(Substitute.For<IReviewJobExecutionStore>());
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IRunnerFleetMonitor)).Returns(fleetMonitor);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(),
            Options.Create(new ReviewLeaseOptions { ClaimCandidateLimit = reservedJobs.Length }),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, Substitute.For<ILogger<ReviewJobWorker>>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        _ = worker.StartAsync(cts.Token);
        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        // The reserved jobs stayed reserved: only the tenant behind them was claimed.
        await leaseStore.DidNotReceive()
            .TryClaimAsync(reservedJobs[0].Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    // A publishing pr_wide pass never dispatches to a runner, so leaving its jobs "for a runner" strands
    // them un-reviewed while every lease offer refuses the manifest. Running them in process is the one
    // deliberate exception to the no-fallback rule.
    [Fact]
    public async Task AJobNoRunnerCanExecute_RunsInProcess_WhenItsPassListPublishesPrWide()
    {
        var prWideClient = Guid.NewGuid();
        var job = new ReviewJob(Guid.NewGuid(), prWideClient, "https://dev.azure.com/org", "proj", "repo", 500, 1);

        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = CreateLeaseStore(job);
        leaseStore.When(store => store.TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()))
            .Do(_ => claimed.TrySetResult());

        var fleetMonitor = Substitute.For<IRunnerFleetMonitor>();
        fleetMonitor.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new RunnerFleetStatus(ReviewExecutionMode.RunnersOnly, 1, null, new HashSet<Guid> { prWideClient }));
        var clients = Substitute.For<MeisterDev.ProPR.Application.Interfaces.IClientRegistry>();
        clients.GetReviewPassesAsync(prWideClient, Arg.Any<CancellationToken>())
            .Returns([new MeisterDev.ProPR.Application.ValueObjects.ReviewPassSpec(Guid.NewGuid(), Scope: ReviewPassScope.PrWide, Shadow: false)]);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(Substitute.For<IReviewJobExecutionStore>());
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IRunnerFleetMonitor)).Returns(fleetMonitor);
        sp.GetService(typeof(MeisterDev.ProPR.Application.Interfaces.IClientRegistry)).Returns(clients);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, Substitute.For<ILogger<ReviewJobWorker>>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        _ = worker.StartAsync(cts.Token);
        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        await leaseStore.Received()
            .TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Worker_ClaimsPendingJobAndTransitionsToProcessing()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(101);
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = CreateLeaseStore(job);
        leaseStore.When(store => store.TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()))
            .Do(_ => claimed.TrySetResult());

        var logger = Substitute.For<ILogger<ReviewJobWorker>>();

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);

        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        // Make the Reviewing processor return null — GetRequiredService will throw,
        // causing SetFailed to be called on the job.
        sp.GetService(typeof(IReviewJobProcessor)).Returns(null);

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        _ = worker.StartAsync(cts.Token);
        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(1));

        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);

        // The job should have been picked up, which means a lease was claimed for it.
        await leaseStore.Received()
            .TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Worker_WhenJobCancelledViaRegistry_MarksStoppedAndDoesNotRequeue()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(555);
        var processingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var leaseStore = CreateLeaseStore(job);
        repo.SetStoppedAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                stopped.TrySetResult();
                return Task.CompletedTask;
            });

        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var token = ci.Arg<CancellationToken>();
                processingStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);

        var registry = new ReviewJobCancellationRegistry();
        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), registry, TimeProvider.System, logger);

        using var hostCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _ = worker.StartAsync(hostCts.Token);
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Manual stop: cancel via the registry while the host-shutdown token stays live.
        Assert.True(registry.Cancel(job.Id));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await worker.StopAsync(CancellationToken.None);

        await repo.Received(1).SetStoppedAsync(job.Id, Arg.Any<CancellationToken>());
        await leaseStore.DidNotReceive().TryReleaseAsync(Arg.Any<ReviewJobLease>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(JobStatus.Stopped, "stopped")]
    [InlineData(JobStatus.Superseded, "superseded")]
    public async Task Worker_PipelineReturnsForAJobStoppedOnAnotherInstance_RecordsTheStopWithoutASuccess(
        JobStatus storedStatus,
        string expectedOutcome)
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(556);
        var leaseStore = CreateLeaseStore(job);

        // A status checkpoint of the pipeline found the stop that another instance stored, and the pipeline returned
        // without an exception before the heartbeat reported the stop.
        repo.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(storedStatus);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var activity = await RunOneJobAndCaptureItsActivityAsync(job, repo, leaseStore, processor);

        Assert.Equal(expectedOutcome, activity.GetTagItem("review_job.outcome"));
        Assert.NotEqual(ActivityStatusCode.Ok, activity.Status);
        await repo.DidNotReceive().SetStoppedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await repo.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await leaseStore.DidNotReceive().TryReleaseAsync(Arg.Any<ReviewJobLease>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(JobStatus.Completed)]
    [InlineData(JobStatus.Cancelled)]
    public async Task Worker_PipelineReturnsForAJobThatWasNotStopped_RecordsACompletedSuccess(JobStatus storedStatus)
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(557);
        var leaseStore = CreateLeaseStore(job);
        repo.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(storedStatus);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var activity = await RunOneJobAndCaptureItsActivityAsync(job, repo, leaseStore, processor);

        Assert.Equal("completed", activity.GetTagItem("review_job.outcome"));
        Assert.Equal(ActivityStatusCode.Ok, activity.Status);
    }

    [Fact]
    public async Task Worker_StoredStatusUnreadableAfterThePipelineReturned_RecordsACompletedSuccessWithoutAFailure()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(558);
        var leaseStore = CreateLeaseStore(job);
        repo.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JobStatus?>(new InvalidOperationException("The database is unreachable.")));
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var activity = await RunOneJobAndCaptureItsActivityAsync(job, repo, leaseStore, processor);

        Assert.Equal("completed", activity.GetTagItem("review_job.outcome"));
        await repo.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     Runs the worker until it has processed <paramref name="job" /> and returns the stopped processing activity of
    ///     that job. The listener selects the activity by its job id tag, because other tests start activities on the
    ///     same source in parallel. It compares the source name with a literal: the activity source calls the listener
    ///     while its static field is initialized, and a read of that field from the listener would find it null.
    /// </summary>
    private static async Task<Activity> RunOneJobAndCaptureItsActivityAsync(
        ReviewJob job,
        IReviewJobExecutionStore repo,
        IReviewJobLeaseStore leaseStore,
        IReviewJobProcessor processor)
    {
        var jobId = job.Id.ToString("D");
        var stopped = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "MeisterProPR.ReviewJobs",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "review_job.process" && Equals(activity.GetTagItem("review_job.id"), jobId))
                {
                    stopped.TrySetResult(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);

        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(), TimeProvider.System, Substitute.For<ILogger<ReviewJobWorker>>());

        using var hostCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _ = worker.StartAsync(hostCts.Token);
        var activity = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);
        return activity;
    }

    [Fact]
    public async Task Worker_IsRunning_BecomesFalseAfterStop()
    {
        var scopeFactory = CreateScopeFactory();
        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);

        using var cts = new CancellationTokenSource();
        _ = worker.StartAsync(cts.Token);
        await WaitUntilAsync(
            () => worker.IsRunning,
            TimeSpan.FromSeconds(1),
            "Worker never entered the running state.");

        Assert.True(worker.IsRunning);

        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
        Assert.False(worker.IsRunning);
    }

    [Fact]
    public async Task Worker_UnhandledException_DoesNotCrashWorker()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(777);
        var jobFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = CreateLeaseStore(job);
        repo.SetFailedAsync(job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                jobFailed.TrySetResult();
                return Task.CompletedTask;
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);

        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        // GetRequiredService throws — simulating unhandled exception in the Reviewing processor.
        sp.GetService(typeof(IReviewJobProcessor)).Returns(null);

        var logger = Substitute.For<ILogger<ReviewJobWorker>>();
        var worker = new ReviewJobWorker(
            scopeFactory, CreateWorkerOptions(), CreateLeaseOptions(),
            CreateMetrics(), CreateCancellationRegistry(),
            TimeProvider.System, logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        _ = worker.StartAsync(cts.Token);

        await jobFailed.Task.WaitAsync(TimeSpan.FromSeconds(1));

        // Worker should still be running despite the exception
        Assert.True(worker.IsRunning);

        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    // Fault isolation is only half the job: the worker surviving is useless if the job it failed says nothing an
    // operator can act on. A provider failure carries the profile, the model and what to try next, and that is
    // what has to reach the recorded failure reason.
    [Fact]
    public async Task Worker_WhenProviderCallFails_RecordsACauseThatNamesTheProfile()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(911);
        var jobFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? recordedReason = null;
        var leaseStore = CreateLeaseStore(job);
        repo.SetFailedAsync(job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                recordedReason = call.ArgAt<string>(1);
                jobFailed.TrySetResult();
                return Task.CompletedTask;
            });

        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(
                new ProviderCallFailedException(
                    new ProviderCallTarget("meisterdev/openAiCompatible", "deepseek-reasoner", "Primary DeepSeek"),
                    ProviderFailureVerdict.Permanent("The provider rejected the credential (HTTP 401).", 401),
                    1,
                    "Check the configured API key or credential source.")));

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        _ = worker.StartAsync(cts.Token);
        await jobFailed.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(worker.IsRunning);
        Assert.NotNull(recordedReason);
        Assert.Contains("Primary DeepSeek", recordedReason, StringComparison.Ordinal);
        Assert.Contains("API key", recordedReason, StringComparison.Ordinal);

        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Worker_WhenProcessorMissing_MarksClaimedJobFailed()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(909);
        var jobFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = CreateLeaseStore(job);
        repo.SetFailedAsync(job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                jobFailed.TrySetResult();
                return Task.CompletedTask;
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);

        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns((object?)null);

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        _ = worker.StartAsync(cts.Token);
        await jobFailed.Task.WaitAsync(TimeSpan.FromSeconds(1));

        await repo.Received().SetFailedAsync(job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());

        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Worker_CapsConcurrentInFlightJobs_WhenParallelExecutionLicensed()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var jobs = Enumerable.Range(1, 5).Select(i => CreateJob(2000 + i)).ToArray();
        var leaseStore = CreateLeaseStore(jobs);

        var startedCount = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                Interlocked.Increment(ref startedCount);
                await release.Task;
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);

        // No ILicenseLimitResolver registered -> no concurrency ceiling applies, so only the configured cap
        // (2) bounds how many of the 5 pending jobs run at once.
        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(maxConcurrentReviewJobs: 2),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            await WaitUntilAsync(
                () => Volatile.Read(ref startedCount) >= 2,
                TimeSpan.FromSeconds(2),
                "Worker never started the capped number of jobs.");

            // Let several more poll cycles elapse; the cap must keep the started count pinned at 2
            // while the in-flight jobs stay blocked.
            await Task.Delay(200, CancellationToken.None);

            Assert.Equal(2, Volatile.Read(ref startedCount));
        }
        finally
        {
            release.TrySetResult();
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // The isolation guarantee the whole feature rests on: with a live runner fleet this process executes
    // nothing at all. Asserted on the processor rather than on a log line, because the guarantee is about
    // where the work runs and nothing else proves that.
    [Fact]
    public async Task Worker_ExecutesNothingItself_WhileARunnerFleetIsActive()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var covered = new[] { CreateJob(4001), CreateJob(4002) };
        var leaseStore = CreateLeaseStore(covered);
        var processor = Substitute.For<IReviewJobProcessor>();

        // Signalled by the monitor itself, so the assertions run only once the worker has actually reached
        // the fleet check. A fixed delay would pass on a worker that faulted before getting there, which
        // is the one outcome this test must not report as success.
        var fleetConsulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fleet = Substitute.For<IRunnerFleetMonitor>();
        fleet.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fleetConsulted.TrySetResult();
                return Task.FromResult(
                    new RunnerFleetStatus(
                        ReviewExecutionMode.RunnersOnly,
                        2,
                        null,
                        covered.Select(job => job.ClientId).ToHashSet()));
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);
        sp.GetService(typeof(IRunnerFleetMonitor)).Returns(fleet);

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(maxConcurrentReviewJobs: 4),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var running = worker.StartAsync(cts.Token);

        try
        {
            await fleetConsulted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(running.IsFaulted, running.Exception?.ToString());

            await processor.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);

            // The jobs are also left alone rather than failed, so a runner can still take them.
            await leaseStore.DidNotReceiveWithAnyArgs().TryClaimAsync(default, default!, default, default);
        }
        finally
        {
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // Runners are scoped to clients and the installation is not, so one tenant running runners must not
    // stop every other tenant's reviews. Those jobs can never be offered to a runner outside their tenant;
    // suppressing them here too would leave them pending forever while the fleet looks perfectly healthy.
    [Fact]
    public async Task Worker_StillExecutes_ForAClientNoActiveRunnerCanServe()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var strandedJob = CreateJob(4101);
        var leaseStore = CreateLeaseStore(strandedJob);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return Task.CompletedTask;
            });

        // A live fleet, but every active runner belongs to some other tenant's clients.
        var fleet = Substitute.For<IRunnerFleetMonitor>();
        fleet.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(
                new RunnerFleetStatus(
                    ReviewExecutionMode.RunnersOnly,
                    1,
                    null,
                    new HashSet<Guid> { Guid.NewGuid() }));

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);
        sp.GetService(typeof(IRunnerFleetMonitor)).Returns(fleet);

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(maxConcurrentReviewJobs: 2),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // The number a replica runs at once is the lower of the configured cap and the resolved ceiling. Raising
    // the setting above the ceiling does not raise how many reviews run. The ceiling of 10 covers the other
    // direction: the mock store caps at whatever cap it is passed, so a ceiling above the configured 4
    // isolates the clamp from the store's own capping.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(10, 4)]
    public async Task Worker_RunsTheLowerOfTheConfiguredCapAndTheResolvedCeiling(
        int ceiling,
        int expectedStarted)
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var jobs = Enumerable.Range(1, 5).Select(i => CreateJob(3000 + i)).ToArray();
        var leaseStore = CreateLeaseStore(jobs);

        var startedCount = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                Interlocked.Increment(ref startedCount);
                await release.Task;
            });

        var worker = new ReviewJobWorker(
            CreateScopeFactoryFor(repo, leaseStore, processor, CountCeilingOf(ceiling)),
            CreateWorkerOptions(maxConcurrentReviewJobs: 4),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            await WaitUntilAsync(
                () => Volatile.Read(ref startedCount) >= expectedStarted,
                TimeSpan.FromSeconds(2),
                "Worker never started the expected number of jobs.");

            // Several more poll cycles: the started count must stay where it is while those reviews are
            // blocked, with four configured and five pending.
            await Task.Delay(200, CancellationToken.None);

            Assert.Equal(expectedStarted, Volatile.Read(ref startedCount));
        }
        finally
        {
            release.TrySetResult();
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // The uncapped claim carries no ceiling, so a capped installation must not reach for it: the ceiling has
    // to be part of the same statement that takes the job, and the cap it carries is the resolved number.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Worker_ClaimsThroughTheCappedClaim_CarryingTheResolvedCeiling(int ceiling)
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(3100);
        var leaseStore = CreateLeaseStore(job);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                started.TrySetResult();
                await release.Task;
            });

        var worker = new ReviewJobWorker(
            CreateScopeFactoryFor(repo, leaseStore, processor, CountCeilingOf(ceiling)),
            CreateWorkerOptions(maxConcurrentReviewJobs: 4),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            release.TrySetResult();
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }

        await leaseStore.Received().TryClaimWithinProcessingCapAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), ceiling, Arg.Any<CancellationToken>());
        await leaseStore.DidNotReceiveWithAnyArgs().TryClaimAsync(default, default!, default, default);
    }

    // Under an unlimited ceiling nothing is counted and the claim goes through the uncapped path. Taking the
    // admission would serialize every claim installation-wide while nothing is being counted.
    [Fact]
    public async Task Worker_ClaimsUncappedAndCountsNothing_UnderAnUnlimitedCeiling()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(3300);
        var leaseStore = CreateLeaseStore(job);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                started.TrySetResult();
                await release.Task;
            });

        var limits = Substitute.For<ILicenseLimitResolver>();
        limits.ResolveAsync(LicenseLimitKey.ConcurrentReviews, Arg.Any<CancellationToken>())
            .Returns(LicenseLimitResolution.Unlimited(LicenseLimitKey.ConcurrentReviews, LicenseLimitSource.License, LicenseStage.Active));

        var worker = new ReviewJobWorker(
            CreateScopeFactoryFor(repo, leaseStore, processor, limits),
            CreateWorkerOptions(maxConcurrentReviewJobs: 4),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            release.TrySetResult();
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }

        await leaseStore.Received().TryClaimAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await leaseStore.DidNotReceiveWithAnyArgs().TryClaimWithinProcessingCapAsync(default, default!, default, default, default);
        await repo.DidNotReceive().CountProcessingJobsAsync(Arg.Any<CancellationToken>());
    }

    // The count decides whether the scan ends early, so it has to be compared against the resolved ceiling
    // rather than against zero: an installation allowed three reviews may claim while two are running.
    [Fact]
    public async Task Worker_LeavesTheScan_WhenTheProcessingCountAlreadyMeetsTheCeiling()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        repo.CountProcessingJobsAsync(Arg.Any<CancellationToken>()).Returns(3);
        var jobs = Enumerable.Range(1, 3).Select(i => CreateJob(3400 + i)).ToArray();
        var leaseStore = CreateLeaseStore(jobs);
        var processor = Substitute.For<IReviewJobProcessor>();

        var worker = new ReviewJobWorker(
            CreateScopeFactoryFor(repo, leaseStore, processor, CountCeilingOf(3)),
            CreateWorkerOptions(maxConcurrentReviewJobs: 4),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            await Task.Delay(200, CancellationToken.None);

            await processor.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
            await leaseStore.DidNotReceiveWithAnyArgs().TryClaimWithinProcessingCapAsync(default, default!, default, default, default);

            // The count is read before the candidate query, so a tick that ends here costs one count and no
            // candidate scan. Reading it per candidate would have queried the window first.
            await leaseStore.DidNotReceiveWithAnyArgs().GetClaimCandidatesAsync(default, default, default);
        }
        finally
        {
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // The race the capped claim closes: this replica's count reports room, because the replica that claimed
    // did so after that count was read. The refusal from the claim itself has to hold, and it has to end the
    // scan rather than move on to the next candidate.
    [Fact]
    public async Task Worker_StartsNothing_WhenTheCappedClaimReportsTheInstallationAtCapacity()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var jobs = Enumerable.Range(1, 3).Select(i => CreateJob(3200 + i)).ToArray();

        var leaseStore = CreateLeaseStore(jobs);
        leaseStore.TryClaimWithinProcessingCapAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ReviewJobCappedClaim.AtCapacity(1, 1));

        var startedCount = 0;
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref startedCount);
                return Task.CompletedTask;
            });

        var worker = new ReviewJobWorker(
            CreateScopeFactoryFor(repo, leaseStore, processor, CountCeilingOf(1)),
            CreateWorkerOptions(maxConcurrentReviewJobs: 4),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            // Several poll cycles: nothing may start, and the scan must stop at the first refusal rather
            // than work through the rest of the window.
            await Task.Delay(200, CancellationToken.None);

            Assert.Equal(0, Volatile.Read(ref startedCount));
            await leaseStore.Received().TryClaimWithinProcessingCapAsync(jobs[0].Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), 1, Arg.Any<CancellationToken>());
            await leaseStore.DidNotReceive().TryClaimWithinProcessingCapAsync(
                jobs[1].Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // A tenant at its own cap keeps its job pending and nothing more. The scan goes on to the next candidate,
    // which belongs to another tenant, so one full tenant does not hold up the queue behind it.
    [Fact]
    public async Task Worker_ClaimsTheNextCandidate_WhenTheCappedClaimReportsTheTenantAtItsCap()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var ofFullTenant = CreateJob(3501);
        var ofOtherTenant = CreateJob(3502);
        var leaseStore = CreateLeaseStore(ofFullTenant, ofOtherTenant);
        leaseStore.TryClaimWithinProcessingCapAsync(ofFullTenant.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ReviewJobCappedClaim.TenantAtCapacity(Guid.NewGuid(), 1, 1));

        var started = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                started.TrySetResult(call.Arg<ReviewJob>().Id);
                return Task.CompletedTask;
            });

        var worker = new ReviewJobWorker(
            CreateScopeFactoryFor(repo, leaseStore, processor, CountCeilingOf(4)),
            CreateWorkerOptions(maxConcurrentReviewJobs: 4),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        try
        {
            Assert.Equal(ofOtherTenant.Id, await started.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }

        await processor.DidNotReceive().ProcessAsync(Arg.Is<ReviewJob>(job => job.Id == ofFullTenant.Id), Arg.Any<CancellationToken>());
    }

    private static ILicenseLimitResolver CountCeilingOf(long cap)
    {
        var limits = Substitute.For<ILicenseLimitResolver>();
        limits.ResolveAsync(LicenseLimitKey.ConcurrentReviews, Arg.Any<CancellationToken>())
            .Returns(LicenseLimitResolution.Of(LicenseLimitKey.ConcurrentReviews, cap, LicenseLimitSource.License, LicenseStage.Active));
        return limits;
    }

    private static IServiceScopeFactory CreateScopeFactoryFor(
        IReviewJobExecutionStore repo,
        IReviewJobLeaseStore leaseStore,
        IReviewJobProcessor processor,
        ILicenseLimitResolver limits)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);
        sp.GetService(typeof(ILicenseLimitResolver)).Returns(limits);
        return scopeFactory;
    }

    // The behaviour that replaces failing jobs by age: a running job is protected by its live lease, so a
    // sweep on this or any other host leaves it alone however long it takes. Nothing consults elapsed
    // processing time any more, and the exemption set that used to protect it is gone with it.
    [Fact]
    public async Task Worker_LeavesARunningJobAlone_WhileItsLeaseIsCurrent()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(1001);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var leaseStore = CreateLeaseStore(job);

        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(job, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                started.TrySetResult();
                await release.Task;
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(25),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Task.Delay(150, CancellationToken.None);

        await repo.DidNotReceive().SetFailedAsync(job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());

        release.TrySetResult();
        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    // A stop issued on another host reaches this one only through the heartbeat. The persisted status
    // already says the job is stopped, so this host must leave it alone: releasing the lease would put a
    // deliberately halted review straight back in the queue.
    [Fact]
    public async Task Worker_WhenAStopDirectiveArrives_DoesNotRequeueOrFailTheJob()
    {
        var repo = Substitute.For<IReviewJobExecutionStore>();
        var job = CreateJob(4242);
        var processingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var leaseStore = CreateLeaseStore(job);
        leaseStore.TryRenewAsync(Arg.Any<ReviewJobLease>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ReviewJobLeaseRenewal.StoppedBecause(ReviewJobStopReason.OperatorStop));

        var processor = Substitute.For<IReviewJobProcessor>();
        processor.ProcessAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var token = ci.Arg<CancellationToken>();
                processingStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(repo);
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(processor);

        // A one-second heartbeat so the directive lands inside the test rather than two minutes later.
        var leaseOptions = Options.Create(
            new ReviewLeaseOptions
            {
                LeaseDurationSeconds = 30,
                HeartbeatIntervalSeconds = 5,
                HeartbeatJitterFraction = 0,
            });

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(),
            leaseOptions,
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = worker.StartAsync(cts.Token);
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(
            () => leaseStore.ReceivedCalls().Any(call =>
                string.Equals(call.GetMethodInfo().Name, nameof(IReviewJobLeaseStore.TryRenewAsync), StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10),
            "The heartbeat never renewed, so no directive could arrive.");

        await Task.Delay(300, CancellationToken.None);

        await leaseStore.DidNotReceive().TryReleaseAsync(Arg.Any<ReviewJobLease>(), Arg.Any<CancellationToken>());
        await repo.DidNotReceive().SetFailedAsync(job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());

        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    // Reclaim runs on the sweep, and the job it takes back is decided by the store, not by the worker
    // reasoning about ages. What the worker owes is that the sweep happens at all, including at startup.
    [Fact]
    public async Task Worker_SweepsForExpiredLeases_AtStartup()
    {
        var expired = new ExpiredReviewJobLease(Guid.NewGuid(), 3, DateTimeOffset.UtcNow.AddMinutes(-5));
        var swept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var leaseStore = CreateLeaseStore();
        leaseStore.GetExpiredLeasesAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ExpiredReviewJobLease>>([expired]));
        leaseStore.TryReclaimAsync(expired, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                swept.TrySetResult();
                return Task.FromResult(ReviewJobReclaimOutcome.Requeued);
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var sp = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(sp);
        sp.GetService(typeof(IReviewJobExecutionStore)).Returns(Substitute.For<IReviewJobExecutionStore>());
        sp.GetService(typeof(IReviewJobLeaseStore)).Returns(leaseStore);
        sp.GetService(typeof(IReviewJobProcessor)).Returns(Substitute.For<IReviewJobProcessor>());

        var worker = new ReviewJobWorker(
            scopeFactory,
            CreateWorkerOptions(),
            CreateLeaseOptions(),
            CreateMetrics(),
            CreateCancellationRegistry(),
            TimeProvider.System,
            Substitute.For<ILogger<ReviewJobWorker>>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = worker.StartAsync(cts.Token);

        await swept.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }
}
