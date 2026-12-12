// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Services;

/// <summary>
///     The review watermark of a job that a user stopped on another instance before this instance saw the stop. The store
///     keeps such a job when the review deletes or completes it, and the watermark then stays where it was, as for a stop
///     that the lease heartbeat reports.
/// </summary>
public partial class ReviewOrchestrationServiceTests
{
    [Fact]
    public async Task ProcessAsync_SkippedJobThatTheStoreKeeps_LeavesTheWatermark()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();
        var job = CreateJob();
        StubUnchangedRevision(prScanRepository, prFetcher, job);

        // The stored status records the stop, so the store refuses to delete the job.
        jobs.DeleteAsync(job.Id, Arg.Any<CancellationToken>()).Returns(false);

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger);
        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).DeleteAsync(job.Id, Arg.Any<CancellationToken>());
        await AssertWatermarkNotSavedAsync(prScanRepository);
    }

    [Fact]
    public async Task ProcessAsync_SkippedJobThatTheStoreDeletes_SavesTheWatermark()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();
        var job = CreateJob();
        StubUnchangedRevision(prScanRepository, prFetcher, job);
        jobs.DeleteAsync(job.Id, Arg.Any<CancellationToken>()).Returns(true);

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger);
        await service.ProcessAsync(job, CancellationToken.None);

        await prScanRepository.Received(1).SetReviewWatermarkAsync(
            job.ClientId,
            Arg.Any<string>(),
            Arg.Any<string>(),
            job.RepositoryId,
            job.PullRequestId,
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    // With a database, the store deletes the job and saves the watermark in one transaction, and the orchestration
    // writes neither on its own. The store receives the stored revision key that the review examined.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessAsync_SkippedJobWithTheSkippedJobStore_LeavesTheDeleteAndTheWatermarkToTheStore(bool deleted)
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();
        var job = CreateJob();
        StubUnchangedRevision(prScanRepository, prFetcher, job);
        var skippedJobs = Substitute.For<ISkippedReviewJobStore>();
        skippedJobs.DeleteAndSaveReviewWatermarkAsync(job, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(deleted);

        var service = CreateService(
            jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger, skippedJobs: skippedJobs);
        await service.ProcessAsync(job, CancellationToken.None);

        await skippedJobs.Received(1).DeleteAndSaveReviewWatermarkAsync(
            job,
            ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId),
            Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertWatermarkNotSavedAsync(prScanRepository);
    }

    [Fact]
    public async Task ProcessAsync_CompletionRefusedForAJobStoppedOnAnotherInstance_LeavesTheWatermark()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();
        var job = CreateJob();
        SetupSuccessfulReview(prFetcher, orchestrator, clientRegistry, job);

        // The stop is stored after the last status checkpoint and before the completion, so the completion statement
        // finds the stop, leaves the job stopped and reports the refusal.
        var stopStored = false;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => stopStored ? JobStatus.Stopped : JobStatus.Processing);
        jobs.SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                stopStored = true;
                return false;
            });

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger);
        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertWatermarkNotSavedAsync(prScanRepository);
    }

    [Fact]
    public async Task ProcessAsync_CompletedJob_SavesTheWatermark()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();
        var job = CreateJob();
        SetupSuccessfulReview(prFetcher, orchestrator, clientRegistry, job);
        var completed = false;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => completed ? JobStatus.Completed : JobStatus.Processing);
        jobs.When(store => store.SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>()))
            .Do(_ => completed = true);

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger);
        await service.ProcessAsync(job, CancellationToken.None);

        await prScanRepository.Received(1).SetReviewWatermarkAsync(
            job.ClientId,
            Arg.Any<string>(),
            Arg.Any<string>(),
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId.ToString(),
            Arg.Any<CancellationToken>());
    }

    // The store answers the completion with whether it completed the job, and the watermark follows that answer. A
    // status read after a refused completion could fail and move the watermark of a job that did not complete, so the
    // orchestration does not read the status after the completion.
    [Fact]
    public async Task ProcessAsync_CompletionRefusedWhileTheStoredStatusIsUnreadable_LeavesTheWatermarkWithoutAFailure()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();
        var job = CreateJob();
        SetupSuccessfulReview(prFetcher, orchestrator, clientRegistry, job);
        var completionAnswered = false;
        var readsAfterTheCompletion = 0;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (!completionAnswered)
                {
                    return Task.FromResult<JobStatus?>(JobStatus.Processing);
                }

                readsAfterTheCompletion++;
                return Task.FromException<JobStatus?>(new InvalidOperationException("The database is unreachable."));
            });
        jobs.SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                completionAnswered = true;
                return false;
            });

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger);
        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        Assert.Equal(0, readsAfterTheCompletion);
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertWatermarkNotSavedAsync(prScanRepository);
    }

    private static void SetupSuccessfulReview(
        IPullRequestFetcher prFetcher,
        IFileByFileReviewOrchestrator orchestrator,
        IClientRegistry clientRegistry,
        ReviewJob job)
    {
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        prFetcher.FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>())
            .Returns(CreatePullRequest());
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());
    }

    private static Task AssertWatermarkNotSavedAsync(IReviewPrScanRepository prScanRepository)
    {
        return prScanRepository.DidNotReceive().SetReviewWatermarkAsync(
            Arg.Any<Guid>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<int>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }
}
