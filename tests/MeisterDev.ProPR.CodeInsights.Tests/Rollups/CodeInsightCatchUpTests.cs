// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.CodeInsights.Rollups;
using MeisterDev.ProPR.CodeInsights.Metrics;
using MeisterDev.ProPR.CodeInsights.Persistence;
using MeisterDev.ProPR.CodeInsights.Ports;
using MeisterDev.ProPR.CodeInsights.Workers;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.CodeInsights.Tests.Rollups;

/// <summary>
///     The two catch-up sweeps: roll-up cells for findings collected before the projection existed, and
///     measurements for pull requests whose closure the synchronization path never saw.
/// </summary>
public sealed class CodeInsightCatchUpTests : IDisposable
{
    [Fact]
    public async Task ModelMaintenanceFailureDoesNotSkipExistingCatchUpConsumers()
    {
        var maintenance = Substitute.For<IModelEvidenceMaintenance>();
        maintenance.SweepAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("analytics unavailable"));
        var projector = Substitute.For<ICodeInsightRollupProjector>();
        var sweeper = Substitute.For<ICodeInsightSealSweeper>();
        await using var services = new ServiceCollection().AddSingleton(maintenance).AddSingleton(projector).AddSingleton(sweeper).BuildServiceProvider();
        var options = Substitute.For<IOptionsMonitor<CodeInsightsOptions>>();
        options.CurrentValue.Returns(new CodeInsightsOptions());
        var worker = new CodeInsightCatchUpWorker(services.GetRequiredService<IServiceScopeFactory>(), options, NullLogger<CodeInsightCatchUpWorker>.Instance);
        await worker.CatchUpOnceAsync(CancellationToken.None);
        await projector.Received(1).BackfillAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await sweeper.Received(1).SweepAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    private static readonly Guid ClientA = Guid.Parse("88888888-8888-8888-8888-888888888888");
    private static readonly Guid ClientB = Guid.Parse("99999999-9999-9999-9999-999999999999");
    private static readonly DateTimeOffset ReviewedAt = new(2026, 3, 11, 9, 0, 0, TimeSpan.Zero);

    private readonly MeisterProPRDbContext _dbContext;
    private readonly CodeInsightFindingStore _store;
    private readonly CodeInsightRollupProjector _projector;
    private readonly CodeInsightRollupReader _reader;
    private readonly CodeInsightSealSweeper _sweeper;
    private readonly ICodeInsightsCollectionGate _gate;
    private readonly ICodeInsightMetricSealer _sealer;
    private readonly IPullRequestFetcher _pullRequests;
    private readonly IJobRepository _jobs;

    public CodeInsightCatchUpTests()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"CodeInsightCatchUpTests-{Guid.NewGuid():N}")
            .Options;
        this._dbContext = new MeisterProPRDbContext(options);
        this._store = new CodeInsightFindingStore(this._dbContext, CreateCodec());

        this._gate = Substitute.For<ICodeInsightsCollectionGate>();
        this._gate.IsCollectionEnabledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);

        this._projector = new CodeInsightRollupProjector(
            this._dbContext,
            this._gate,
            NullLogger<CodeInsightRollupProjector>.Instance);
        this._reader = new CodeInsightRollupReader(this._dbContext);

        this._sealer = Substitute.For<ICodeInsightMetricSealer>();
        this._sealer
            .SealAsync(Arg.Any<CodeInsightPullRequestKey>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);

        this._pullRequests = Substitute.For<IPullRequestFetcher>();
        this.WithProviderStatus(PrStatus.Completed);

        this._jobs = Substitute.For<IJobRepository>();
        this._jobs.GetById(Arg.Any<Guid>()).Returns(call => new ReviewJob(
            (Guid)call[0],
            ClientA,
            "https://dev.azure.com/org",
            "project",
            "repo-1",
            7,
            1));

        this.CloseObserver = Substitute.For<ICodeInsightCloseObserver>();

        this._sweeper = new CodeInsightSealSweeper(
            this._dbContext,
            this._sealer,
            this._gate,
            this._jobs,
            NullLogger<CodeInsightSealSweeper>.Instance,
            this._pullRequests,
            this.CloseObserver);
    }

    /// <summary>The close observation the sweep runs before it seals.</summary>
    public ICodeInsightCloseObserver CloseObserver { get; }

    public void Dispose()
    {
        this._dbContext.Dispose();
    }

    [Fact]
    public async Task TheBackfillProjectsFindingsThatHaveNoCellsAtAll()
    {
        // Everything collected before the projection existed is invisible in every view until this runs.
        await this.SeedFindingsOnlyAsync(ClientA, "repo-1", 7, ["a.cs", "b.cs"]);

        Assert.Equal(0, await this._reader.GetTotalAsync(this.Window(ClientA)));

        Assert.Equal(1, await this._projector.BackfillAsync(10));

        Assert.Equal(2, await this._reader.GetTotalAsync(this.Window(ClientA)));
    }

    [Fact]
    public async Task TheBackfillLeavesAlreadyProjectedJobsAlone()
    {
        var jobId = await this.SeedFindingsOnlyAsync(ClientA, "repo-1", 7, ["a.cs"]);
        await this._projector.ProjectJobAsync(jobId);

        Assert.Equal(0, await this._projector.BackfillAsync(10));
        Assert.Equal(1, await this._reader.GetTotalAsync(this.Window(ClientA)));
    }

    [Fact]
    public async Task TheBackfillIsBoundedAndResumes()
    {
        await this.SeedFindingsOnlyAsync(ClientA, "repo-1", 1, ["a.cs"]);
        await this.SeedFindingsOnlyAsync(ClientA, "repo-1", 2, ["b.cs"]);
        await this.SeedFindingsOnlyAsync(ClientA, "repo-1", 3, ["c.cs"]);

        Assert.Equal(2, await this._projector.BackfillAsync(2));
        // The candidates are whatever is still missing, so the next sweep simply finds less to do.
        Assert.Equal(1, await this._projector.BackfillAsync(2));
        Assert.Equal(0, await this._projector.BackfillAsync(2));
        Assert.Equal(3, await this._reader.GetTotalAsync(this.Window(ClientA)));
    }

    [Fact]
    public async Task AnOptedOutClientsBacklogCannotOccupyTheBatch()
    {
        // Applied while selecting, not after: an opted-out client's findings can never be projected, so letting
        // them into the batch would starve the clients that can make progress.
        await this.SeedFindingsOnlyAsync(ClientB, "repo-1", 1, ["closed.cs"]);
        await this.SeedFindingsOnlyAsync(ClientA, "repo-1", 2, ["open.cs"]);
        this._gate.IsCollectionEnabledAsync(ClientB, Arg.Any<CancellationToken>()).Returns(false);

        Assert.Equal(1, await this._projector.BackfillAsync(1));

        Assert.Equal(1, await this._reader.GetTotalAsync(this.Window(ClientA)));
        Assert.Equal(0, await this._reader.GetTotalAsync(this.Window(ClientB)));
    }

    [Fact]
    public async Task TheSealSweepSealsAQuietPullRequestTheProviderReportsAsFinished()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);
        this.WithProviderStatus(PrStatus.Completed);

        Assert.Equal(1, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._sealer.Received(1).SealAsync(
            Arg.Is<CodeInsightPullRequestKey>(key =>
                key.ClientId == ClientA && key.RepositoryId == "repo-1" && key.PullRequestId == 7),
            "Completed",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAbandonedPullRequestSealsWithItsOwnState()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);
        this.WithProviderStatus(PrStatus.Abandoned);

        Assert.Equal(1, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._sealer.Received(1).SealAsync(
            Arg.Any<CodeInsightPullRequestKey>(),
            "Abandoned",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AStillOpenPullRequestIsLeftAlone()
    {
        // The provider also answers Active for a transient failure, which is the safe answer: a measurement
        // postponed is recoverable, one sealed against a wrong status is not.
        await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);
        this.WithProviderStatus(PrStatus.Active);

        Assert.Equal(0, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._sealer.DidNotReceive().SealAsync(
            Arg.Any<CodeInsightPullRequestKey>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APullRequestStillSeeingActivityIsNotAskedAbout()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 1);

        Assert.Equal(0, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._pullRequests.DidNotReceive().FetchRefAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<int>(),
            Arg.Any<Guid?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAlreadyMeasuredPullRequestIsNotAskedAboutAgain()
    {
        var aggregateId = await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);
        await this.WriteSealAsync(aggregateId, ClientA, "repo-1", 7);

        Assert.Equal(0, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._pullRequests.DidNotReceive().FetchRefAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<int>(),
            Arg.Any<Guid?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnOptedOutClientIsNotAskedAboutEither()
    {
        await this.SeedQuietAsync(ClientB, "repo-1", 7, idleDays: 30);
        this._gate.IsCollectionEnabledAsync(ClientB, Arg.Any<CancellationToken>()).Returns(false);

        Assert.Equal(0, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._pullRequests.DidNotReceive().FetchRefAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<int>(),
            Arg.Any<Guid?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OneUnreachablePullRequestDoesNotEndTheSweepForTheRest()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);
        await this.SeedQuietAsync(ClientA, "repo-1", 8, idleDays: 29);

        var calls = 0;
        this._pullRequests
            .FetchRefAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1
                ? throw new HttpRequestException("the provider is unreachable")
                : Task.FromResult(new PullRequestRef("feature", "main", PrStatus.Completed)));

        Assert.Equal(1, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));
    }

    [Fact]
    public async Task WithoutAProviderAdapterTheSweepDoesNothingRatherThanFailing()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);

        var offline = new CodeInsightSealSweeper(
            this._dbContext,
            this._sealer,
            this._gate,
            this._jobs,
            NullLogger<CodeInsightSealSweeper>.Instance);

        Assert.Equal(0, await offline.SweepAsync(10, TimeSpan.FromDays(7)));
    }

    [Fact]
    public async Task AFailingCandidateSelectionEndsTheSweepWithoutSealingOrThrowing()
    {
        var aggregateId = await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);

        // A disposed context makes every query of the candidate selection throw.
        var failingContext = new MeisterProPRDbContext(
            new DbContextOptionsBuilder<MeisterProPRDbContext>()
                .UseInMemoryDatabase($"CodeInsightCatchUpTests-failing-{Guid.NewGuid():N}")
                .Options);
        await failingContext.DisposeAsync();

        var sweeper = new CodeInsightSealSweeper(
            failingContext,
            this._sealer,
            this._gate,
            this._jobs,
            NullLogger<CodeInsightSealSweeper>.Instance,
            this._pullRequests,
            this.CloseObserver);

        Assert.Equal(0, await sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._pullRequests.DidNotReceive().FetchRefAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<int>(),
            Arg.Any<Guid?>(),
            Arg.Any<CancellationToken>());
        await this._sealer.DidNotReceive().SealAsync(
            Arg.Any<CodeInsightPullRequestKey>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        var aggregate = await this._dbContext.CodeInsightPullRequests.SingleAsync(row => row.Id == aggregateId);
        Assert.Null(aggregate.LastSealAttemptAt);
    }

    [Fact]
    public async Task APullRequestWhoseReviewJobIsGoneIsLeftUnmeasuredRatherThanGuessedAt()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);
        this._jobs.GetById(Arg.Any<Guid>()).Returns((ReviewJob?)null);

        Assert.Equal(0, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        await this._sealer.DidNotReceive().SealAsync(
            Arg.Any<CodeInsightPullRequestKey>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheSweepTakesTheMostRecentlyActivePullRequestsFirst()
    {
        // A pull request that closed last week is worth far more to a current metric than one quiet for a year.
        await this.SeedQuietAsync(ClientA, "repo-1", 100, idleDays: 300);
        await this.SeedQuietAsync(ClientA, "repo-1", 200, idleDays: 8);

        Assert.Equal(1, await this._sweeper.SweepAsync(1, TimeSpan.FromDays(7)));

        await this._sealer.Received(1).SealAsync(
            Arg.Is<CodeInsightPullRequestKey>(key => key.PullRequestId == 200),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheSweepRotatesItsQueueSoAnUnsealedCandidateIsNotReExaminedForever()
    {
        // Ordering by activity alone re-presents the same newest rows on every cycle, so a candidate below the
        // cap when it went quiet would sink further with every sweep and never be examined.
        await this.SeedQuietAsync(ClientA, "repo-1", 100, idleDays: 30);
        await this.SeedQuietAsync(ClientA, "repo-1", 200, idleDays: 8);
        this.WithProviderStatus(PrStatus.Active);

        Assert.Equal(0, await this._sweeper.SweepAsync(1, TimeSpan.FromDays(7)));
        Assert.Equal(0, await this._sweeper.SweepAsync(1, TimeSpan.FromDays(7)));

        await this._pullRequests.Received(1).FetchRefAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            200,
            Arg.Any<Guid?>(),
            Arg.Any<CancellationToken>());
        await this._pullRequests.Received(1).FetchRefAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            100,
            Arg.Any<Guid?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAggregateWithNoFindingsDoesNotConsumeARowOfTheCap()
    {
        // Without a finding there is no review job to resolve the provider scope from, so the row can never
        // produce a seal. Counted against the cap it would starve one that can. The unmeasurable row is seeded
        // as the more recently active of the two, so it wins the ordering and takes the only slot unless it is
        // excluded before the cap is applied.
        await this.SeedAggregateWithoutFindingsAsync(ClientA, "repo-1", 300, idleDays: 8);
        await this.SeedQuietAsync(ClientA, "repo-1", 400, idleDays: 30);
        this.WithProviderStatus(PrStatus.Completed);

        Assert.Equal(1, await this._sweeper.SweepAsync(1, TimeSpan.FromDays(7)));

        await this._sealer.Received(1).SealAsync(
            Arg.Is<CodeInsightPullRequestKey>(key => key.PullRequestId == 400),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ASweepStampsItsAttemptEvenWhenNothingIsSealed()
    {
        var aggregateId = await this.SeedQuietAsync(ClientA, "repo-1", 7, idleDays: 30);
        this.WithProviderStatus(PrStatus.Active);

        Assert.Equal(0, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        var aggregate = await this._dbContext.CodeInsightPullRequests.SingleAsync(row => row.Id == aggregateId);
        Assert.NotNull(aggregate.LastSealAttemptAt);
    }

    [Fact]
    public async Task TheSweepObservesThePullRequestsThreadsBeforeItSeals()
    {
        // The sweep is the path that seals a pull request nobody watched close, so its human threads were last
        // judged while they were open. Judging them again after the seal could change nothing.
        await this.SeedQuietAsync(ClientA, "repo-1", 51, idleDays: 30);
        this.WithProviderStatus(PrStatus.Completed);

        await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7));

        Received.InOrder(() =>
        {
            this.CloseObserver.ObserveAsync(
                Arg.Any<CodeInsightPullRequestKey>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
            this._sealer.SealAsync(
                Arg.Any<CodeInsightPullRequestKey>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task TheObservationIsAddressedWithTheProviderScopeOfTheReviewJob()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 52, idleDays: 30);
        this.WithProviderStatus(PrStatus.Completed);

        await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7));

        await this.CloseObserver.Received(1).ObserveAsync(
            Arg.Is<CodeInsightPullRequestKey>(key =>
                key.ClientId == ClientA && key.RepositoryId == "repo-1" && key.PullRequestId == 52),
            "https://dev.azure.com/org",
            "project",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APullRequestStillOpenAtTheProviderIsNotObserved()
    {
        // Its threads are still being observed by the active passes, and there is nothing to seal yet.
        await this.SeedQuietAsync(ClientA, "repo-1", 53, idleDays: 30);
        this.WithProviderStatus(PrStatus.Active);

        await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7));

        await this.CloseObserver.DidNotReceive().ObserveAsync(
            Arg.Any<CodeInsightPullRequestKey>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAlreadySealedPullRequestIsNeitherObservedNorAskedAbout()
    {
        // Its measurement is written and cannot move, so an observation could only spend a provider call and a
        // model call on a judgement no metric will ever read.
        var aggregateId = await this.SeedQuietAsync(ClientA, "repo-1", 54, idleDays: 30);
        await this.WriteSealAsync(aggregateId, ClientA, "repo-1", 54);
        this.WithProviderStatus(PrStatus.Completed);

        await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7));

        await this.CloseObserver.DidNotReceive().ObserveAsync(
            Arg.Any<CodeInsightPullRequestKey>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await this._pullRequests.DidNotReceive().FetchRefAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<int>(),
            Arg.Any<Guid?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailingObservationStillLeavesThePullRequestSealed()
    {
        await this.SeedQuietAsync(ClientA, "repo-1", 55, idleDays: 30);
        this.WithProviderStatus(PrStatus.Completed);
        this.CloseObserver
            .ObserveAsync(
                Arg.Any<CodeInsightPullRequestKey>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the provider is unreachable"));

        Assert.Equal(1, await this._sweeper.SweepAsync(10, TimeSpan.FromDays(7)));

        // The sweep has to have tried the observation and sealed anyway; a return value alone would also hold
        // for a sweep that never observed at all.
        Received.InOrder(() =>
        {
            this.CloseObserver.ObserveAsync(
                Arg.Any<CodeInsightPullRequestKey>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
            this._sealer.SealAsync(
                Arg.Any<CodeInsightPullRequestKey>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
        });
        await this._sealer.Received(1).SealAsync(
            Arg.Is<CodeInsightPullRequestKey>(key => key.PullRequestId == 55),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithoutACloseObserverTheSweepStillSeals()
    {
        // An installation without the observation registered keeps the measurement it had; it simply takes it
        // from the judgements already recorded.
        var sweeper = new CodeInsightSealSweeper(
            this._dbContext,
            this._sealer,
            this._gate,
            this._jobs,
            NullLogger<CodeInsightSealSweeper>.Instance,
            this._pullRequests);

        await this.SeedQuietAsync(ClientA, "repo-1", 56, idleDays: 30);
        this.WithProviderStatus(PrStatus.Completed);

        Assert.Equal(1, await sweeper.SweepAsync(10, TimeSpan.FromDays(7)));
    }

    private void WithProviderStatus(PrStatus status)
    {
        this._pullRequests
            .FetchRefAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(new PullRequestRef("feature", "main", status));
    }

    private CodeInsightRollupQuery Window(params Guid[] clientIds)
    {
        return new CodeInsightRollupQuery(clientIds, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31));
    }

    /// <summary>Materialises findings without projecting them, as a pre-projection collection would have.</summary>
    private async Task<Guid> SeedFindingsOnlyAsync(
        Guid clientId,
        string repositoryId,
        long pullRequestId,
        string[] files)
    {
        var jobId = Guid.NewGuid();
        var key = new CodeInsightPullRequestKey(clientId, repositoryId, pullRequestId);
        var snapshots = files
            .Select((file, ordinal) => new CodeInsightFindingSnapshot(
                ordinal,
                file,
                10 + ordinal,
                CommentSeverity.Error,
                $"Finding {ordinal} in {file}",
                "Baseline",
                null,
                null,
                false,
                ReviewCommentScopeRelation.OnChangedLine,
                null,
                $"thread-{jobId:N}-{ordinal}",
                $"comment-{jobId:N}-{ordinal}"))
            .ToList();

        await this._store.MaterialiseFindingsAsync(key, jobId, $"rev-{jobId:N}", ReviewedAt, snapshots);
        return jobId;
    }

    /// <summary>Seeds a collected pull request whose last activity is the given number of days ago.</summary>
    private async Task<Guid> SeedQuietAsync(Guid clientId, string repositoryId, long pullRequestId, int idleDays)
    {
        await this.SeedFindingsOnlyAsync(clientId, repositoryId, pullRequestId, ["a.cs"]);

        var aggregate = await this._dbContext.CodeInsightPullRequests
            .SingleAsync(candidate => candidate.ClientId == clientId
                                      && candidate.RepositoryId == repositoryId
                                      && candidate.PullRequestId == pullRequestId);
        aggregate.LastActivityAt = DateTimeOffset.UtcNow.AddDays(-idleDays);
        await this._dbContext.SaveChangesAsync();
        return aggregate.Id;
    }

    /// <summary>
    ///     Seeds a collected pull request that has no findings under it, as a review that produced none leaves
    ///     behind once a human comment created the aggregate.
    /// </summary>
    private async Task<Guid> SeedAggregateWithoutFindingsAsync(
        Guid clientId,
        string repositoryId,
        long pullRequestId,
        int idleDays)
    {
        var aggregate = new CodeInsightPullRequest
        {
            Id = Guid.CreateVersion7(),
            ClientId = clientId,
            RepositoryId = repositoryId,
            PullRequestId = pullRequestId,
            PullRequestState = "Active",
            LastActivityAt = DateTimeOffset.UtcNow.AddDays(-idleDays),
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-idleDays),
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-idleDays),
        };

        this._dbContext.CodeInsightPullRequests.Add(aggregate);
        await this._dbContext.SaveChangesAsync();
        return aggregate.Id;
    }

    private async Task WriteSealAsync(Guid aggregateId, Guid clientId, string repositoryId, long pullRequestId)
    {
        this._dbContext.CodeInsightPullRequestMetrics.Add(
            new CodeInsightPullRequestMetric
            {
                Id = Guid.CreateVersion7(),
                CodeInsightPullRequestId = aggregateId,
                ClientId = clientId,
                RepositoryId = repositoryId,
                PullRequestId = pullRequestId,
                AddressedCount = 1,
                ResolvedCount = 1,
                Precision = 1d,
                CloseState = "Completed",
                SealedAt = DateTimeOffset.UtcNow,
                SealedOn = DateOnly.FromDateTime(DateTime.UtcNow),
            });
        await this._dbContext.SaveChangesAsync();
    }

    private static ISecretProtectionCodec CreateCodec()
    {
        return new SecretProtectionCodec(new EphemeralDataProtectionProvider());
    }
}
