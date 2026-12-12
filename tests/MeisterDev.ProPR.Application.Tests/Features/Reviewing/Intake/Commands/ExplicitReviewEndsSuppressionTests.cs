// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.RestartReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Intake.Commands;

/// <summary>
///     A review that a user starts through the API or a restart ends the pause of automatic reviews that a stop
///     recorded for the pull request.
/// </summary>
public sealed class ExplicitReviewEndsSuppressionTests
{
    private static readonly Guid ClientId = Guid.Parse("88888888-8888-8888-8888-888888888888");

    // The pull request on the scope and in the project of the job and of the request. The store matches the other
    // spellings of the project.
    private static readonly PullRequestReviewSuppressionKey Key = new(ClientId, "https://dev.azure.com/org", "proj", "repo", 42);

    private readonly IPullRequestReviewSuppressionStore _suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubmitReviewJob_AnExplicitRequestEndsThePause_WhetherItQueuesAJobOrFindsTheRunningOne(bool duplicate)
    {
        var store = Substitute.For<IReviewJobIntakeStore>();
        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 42, 3);
        store.FindActiveJobAsync(ClientId, Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>()).Returns(duplicate ? job : null);
        store.CreatePendingJobAsync(ClientId, Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>()).Returns(job);
        var queue = Substitute.For<IReviewExecutionQueue>();
        var sut = new SubmitReviewJobHandler(store, queue, NullLogger<SubmitReviewJobHandler>.Instance, suppressionStore: this._suppressions);

        var result = await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, Request(), IsExplicitRequest: true));

        Assert.Equal(job.Id, result.JobId);
        await this._suppressions.Received(1).ClearPullRequestAsync(Key, Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        if (duplicate)
        {
            await store.DidNotReceiveWithAnyArgs().CreatePendingJobAsync(default, default!, default);
        }
        else
        {
            // The pause ends after the job is queued, so a failed queueing leaves the pause in place.
            Received.InOrder(() =>
            {
                store.CreatePendingJobAsync(ClientId, Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>());
                queue.EnqueueAsync(job.Id, Arg.Any<CancellationToken>());
                this._suppressions.ClearPullRequestAsync(Key, Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
            });
        }
    }

    [Fact]
    public async Task SubmitReviewJob_ThatFailsToQueueTheJobLeavesThePause()
    {
        var store = Substitute.For<IReviewJobIntakeStore>();
        store.CreatePendingJobAsync(ClientId, Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 42, 3));
        var queue = Substitute.For<IReviewExecutionQueue>();
        queue.EnqueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => throw new InvalidOperationException("queue unavailable"));
        var sut = new SubmitReviewJobHandler(store, queue, NullLogger<SubmitReviewJobHandler>.Instance, suppressionStore: this._suppressions);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.HandleAsync(new SubmitReviewJobCommand(ClientId, Request(), IsExplicitRequest: true)));

        await this._suppressions.DidNotReceiveWithAnyArgs().ClearPullRequestAsync(default!, default);
    }

    [Fact]
    public async Task SubmitReviewJob_AnAutomaticTriggerLeavesThePause()
    {
        var store = Substitute.For<IReviewJobIntakeStore>();
        store.CreatePendingJobAsync(ClientId, Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 42, 3));
        var sut = new SubmitReviewJobHandler(
            store, Substitute.For<IReviewExecutionQueue>(), NullLogger<SubmitReviewJobHandler>.Instance, suppressionStore: this._suppressions);

        await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, Request()));

        await this._suppressions.DidNotReceiveWithAnyArgs().ClearPullRequestAsync(default!, default);
    }

    [Fact]
    public async Task RestartReviewJob_EndsThePauseOnceTheRestartIsQueued()
    {
        var jobs = Substitute.For<IJobRepository>();
        var failed = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 42, 3) { Status = JobStatus.Failed };
        jobs.GetById(failed.Id).Returns(failed);
        jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>()).Returns(new TryAddReviewJobResult(true, null, 0));
        var queue = Substitute.For<IReviewExecutionQueue>();
        var sut = new RestartReviewJobHandler(jobs, queue, NullLogger<RestartReviewJobHandler>.Instance, this._suppressions);

        var result = await sut.HandleAsync(new RestartReviewJobCommand(failed.Id));

        Assert.Equal(RestartReviewJobOutcome.Restarted, result.Outcome);
        Received.InOrder(() =>
        {
            jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
            queue.EnqueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
            this._suppressions.ClearPullRequestAsync(Key, Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        });
    }

    // The restarted job is queued when the request is cancelled, and the pause still ends: the removal ignores the
    // request's cancellation.
    [Fact]
    public async Task RestartReviewJob_RequestCancelledAfterTheRestartIsQueued_StillEndsThePause()
    {
        var jobs = Substitute.For<IJobRepository>();
        var failed = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 42, 3) { Status = JobStatus.Failed };
        jobs.GetById(failed.Id).Returns(failed);
        jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>()).Returns(new TryAddReviewJobResult(true, null, 0));
        using var request = new CancellationTokenSource();
        var queue = Substitute.For<IReviewExecutionQueue>();
        queue.EnqueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            request.Cancel();
            return Task.CompletedTask;
        });
        var sut = new RestartReviewJobHandler(jobs, queue, NullLogger<RestartReviewJobHandler>.Instance, this._suppressions);

        var result = await sut.HandleAsync(new RestartReviewJobCommand(failed.Id), request.Token);

        Assert.Equal(RestartReviewJobOutcome.Restarted, result.Outcome);
        await this._suppressions.Received(1).ClearPullRequestAsync(Key, Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
    }

    [Fact]
    public async Task RestartReviewJob_ThatIsRefusedLeavesThePause()
    {
        var jobs = Substitute.For<IJobRepository>();
        var completed = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 42, 3) { Status = JobStatus.Completed };
        jobs.GetById(completed.Id).Returns(completed);
        var sut = new RestartReviewJobHandler(jobs, Substitute.For<IReviewExecutionQueue>(), NullLogger<RestartReviewJobHandler>.Instance, this._suppressions);

        await sut.HandleAsync(new RestartReviewJobCommand(completed.Id));

        await this._suppressions.DidNotReceiveWithAnyArgs().ClearPullRequestAsync(default!, default);
    }

    private static SubmitReviewJobRequestDto Request() =>
        new("https://dev.azure.com/org", "proj", "repo", 42, 3) { Provider = ScmProvider.AzureDevOps };
}
