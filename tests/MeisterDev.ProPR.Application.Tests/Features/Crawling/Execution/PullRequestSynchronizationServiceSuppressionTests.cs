// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Crawling.Execution;

/// <summary>
///     What the crawl and the webhooks do with a pull request whose review a user stopped. The suppression holds while
///     the head commit stays the one recorded at the stop.
/// </summary>
public sealed class PullRequestSynchronizationServiceSuppressionTests
{
    private static readonly Guid ClientId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly PullRequestReviewSuppressionKey Key = new(ClientId, "https://dev.azure.com/org", "project", "repo-1", 42);

    [Theory]
    [InlineData(PullRequestActivationSource.Crawl, "crawl discovery")]
    [InlineData(PullRequestActivationSource.Webhook, "pull request updated")]
    public async Task SynchronizeAsync_WhenAUserStoppedTheReviewAtThisHead_QueuesNothing(
        PullRequestActivationSource activationSource,
        string summaryLabel)
    {
        var jobs = CreateJobs();
        var suppressions = CreateSuppressions("head-sha");
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(activationSource, summaryLabel, "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.AutomaticReviewsSuppressed, outcome.ReviewDecision);
        await jobs.DidNotReceiveWithAnyArgs().TryAddIfNoActiveDuplicateAsync(default!, default);
        await suppressions.DidNotReceiveWithAnyArgs().ClearIfUnchangedAsync(default!, default);
    }

    [Theory]
    [InlineData(PullRequestActivationSource.Crawl, "crawl discovery")]
    [InlineData(PullRequestActivationSource.Webhook, "pull request updated")]
    public async Task SynchronizeAsync_WhenTheHeadChangedSinceTheStop_EndsTheSuppressionAndQueuesTheReview(
        PullRequestActivationSource activationSource,
        string summaryLabel)
    {
        var jobs = CreateJobs();
        var suppressions = CreateSuppressions("stopped-head");
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(activationSource, summaryLabel, "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        await suppressions.Received(1).ClearIfUnchangedAsync(
            Arg.Is<PullRequestReviewSuppression>(suppression => suppression.Key == Key && suppression.HeadSha == "stopped-head"),
            Arg.Any<CancellationToken>());
        await jobs.Received(1).TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SynchronizeAsync_WhenTheStopRecordedNoHead_RecordsTheCurrentHeadAndQueuesNothing()
    {
        var jobs = CreateJobs();
        var suppressions = CreateSuppressions(null);
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Crawl, "crawl discovery", "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.AutomaticReviewsSuppressed, outcome.ReviewDecision);
        await suppressions.Received(1).RecordHeadAsync(
            Arg.Is<PullRequestReviewSuppression>(suppression => suppression.Key == Key && suppression.HeadSha == null),
            "head-sha",
            Arg.Any<CancellationToken>());
        await suppressions.DidNotReceiveWithAnyArgs().SuppressAsync(default!, default);
        await jobs.DidNotReceiveWithAnyArgs().TryAddIfNoActiveDuplicateAsync(default!, default);
    }

    [Theory]
    [InlineData(PullRequestActivationSource.Crawl, "crawl discovery")]
    [InlineData(PullRequestActivationSource.Webhook, "pull request updated")]
    public async Task SynchronizeAsync_WhenAUserStopsThePullRequestWhileThePassPreparesIt_QueuesNothing(
        PullRequestActivationSource activationSource,
        string summaryLabel)
    {
        // The first read finds no suppression; the stop writes it before the pass queues its job.
        var jobs = CreateJobs();
        var suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();
        suppressions.GetAsync(Key, Arg.Any<CancellationToken>())
            .Returns((PullRequestReviewSuppression?)null, new PullRequestReviewSuppression(Key, "head-sha", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(activationSource, summaryLabel, "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.AutomaticReviewsSuppressed, outcome.ReviewDecision);
        await suppressions.Received(2).GetAsync(Key, Arg.Any<CancellationToken>());
        await jobs.DidNotReceiveWithAnyArgs().TryAddIfNoActiveDuplicateAsync(default!, default);
    }

    [Fact]
    public async Task SynchronizeAsync_ReadsTheSuppressionAgainImmediatelyBeforeQueueingTheJob()
    {
        var jobs = CreateJobs();
        var suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();
        suppressions.GetAsync(Key, Arg.Any<CancellationToken>()).Returns((PullRequestReviewSuppression?)null);
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Webhook, "pull request updated", "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        Received.InOrder(() =>
        {
            suppressions.GetAsync(Key, Arg.Any<CancellationToken>());
            suppressions.GetAsync(Key, Arg.Any<CancellationToken>());
            jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task SynchronizeAsync_WhenTheSecondReadFindsAStopOfAnotherHead_QueuesTheReview()
    {
        var jobs = CreateJobs();
        var suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();
        suppressions.GetAsync(Key, Arg.Any<CancellationToken>())
            .Returns((PullRequestReviewSuppression?)null, new PullRequestReviewSuppression(Key, "older-head", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Crawl, "crawl discovery", "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        await suppressions.DidNotReceiveWithAnyArgs().ClearIfUnchangedAsync(default!, default);
    }

    [Fact]
    public async Task SynchronizeAsync_ForAManualStart_DoesNotReadTheSuppression()
    {
        var jobs = CreateJobs();
        var suppressions = CreateSuppressions("head-sha");
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Manual, "an explicitly requested review", "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        await suppressions.DidNotReceiveWithAnyArgs().GetAsync(default!, default);
    }

    [Fact]
    public async Task SynchronizeAsync_WhenTheSuppressionCannotBeRead_ContinuesThePass()
    {
        var jobs = CreateJobs();
        var suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();
        suppressions.GetAsync(Arg.Any<PullRequestReviewSuppressionKey>(), Arg.Any<CancellationToken>())
            .Returns<PullRequestReviewSuppression?>(_ => throw new InvalidOperationException("store unavailable"));
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Webhook, "pull request updated", "head-sha"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
    }

    [Fact]
    public async Task PrepareAsync_ForTheScheduledCrawl_CompletesWithoutAJobWhileTheHeadIsUnchanged()
    {
        var jobs = CreateJobs();
        var suppressions = CreateSuppressions("HEAD-SHA");
        var sut = CreateService(jobs, suppressions);

        var prepared = await sut.PrepareAsync(CreateRequest(PullRequestActivationSource.Crawl, "crawl discovery", "head-sha"));
        var outcome = await prepared.CompleteAsync();

        Assert.Equal(PullRequestSynchronizationReviewDecision.AutomaticReviewsSuppressed, outcome.ReviewDecision);
        await jobs.DidNotReceiveWithAnyArgs().TryAddIfNoActiveDuplicateAsync(default!, default);
    }

    [Theory]
    [InlineData(PrStatus.Completed, PullRequestActivationSource.Crawl)]
    [InlineData(PrStatus.Abandoned, PullRequestActivationSource.Webhook)]
    [InlineData(PrStatus.Completed, PullRequestActivationSource.Manual)]
    public async Task SynchronizeAsync_ForAMergedOrClosedPullRequest_RemovesThePause(PrStatus status, PullRequestActivationSource activationSource)
    {
        var jobs = CreateJobs();
        var suppressions = CreateSuppressions("head-sha");
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(CreateRequest(activationSource, "pull request closed", "head-sha") with { PullRequestStatus = status });

        Assert.Equal(PullRequestSynchronizationLifecycleDecision.NoActiveJobsToCancel, outcome.LifecycleDecision);
        await suppressions.Received(1).ClearAsync(Key, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SynchronizeAsync_WhenThePauseOfAClosedPullRequestCannotBeRemoved_CompletesTheLifecyclePass()
    {
        var jobs = CreateJobs();
        var suppressions = CreateSuppressions("head-sha");
        suppressions.ClearAsync(Arg.Any<PullRequestReviewSuppressionKey>(), Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new InvalidOperationException("store unavailable"));
        var sut = CreateService(jobs, suppressions);

        var outcome = await sut.SynchronizeAsync(
            CreateRequest(PullRequestActivationSource.Crawl, "crawl discovery", "head-sha") with { PullRequestStatus = PrStatus.Abandoned });

        Assert.Equal(PullRequestSynchronizationLifecycleDecision.NoActiveJobsToCancel, outcome.LifecycleDecision);
    }

    private static IPullRequestReviewSuppressionStore CreateSuppressions(string? stoppedHead)
    {
        var suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();
        suppressions.GetAsync(Arg.Any<PullRequestReviewSuppressionKey>(), Arg.Any<CancellationToken>())
            .Returns(new PullRequestReviewSuppression(Key, stoppedHead, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        return suppressions;
    }

    private static IJobRepository CreateJobs()
    {
        var jobs = Substitute.For<IJobRepository>();
        jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns([]);
        jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(new TryAddReviewJobResult(true, null, 0));
        jobs.GetLatestRefusedAdmissionAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns((RefusedReviewAdmission?)null);
        return jobs;
    }

    private static PullRequestSynchronizationService CreateService(IJobRepository jobs, IPullRequestReviewSuppressionStore suppressions)
    {
        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewEveryIncrementEnabledAsync(ClientId, Arg.Any<CancellationToken>()).Returns(true);
        clientRegistry.GetReviewAdmissionPolicyAsync(ClientId, Arg.Any<CancellationToken>()).Returns(new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 5));

        return new PullRequestSynchronizationService(
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
            jobs,
            NullLogger<PullRequestSynchronizationService>.Instance,
            clientRegistry: clientRegistry,
            reviewSuppressionStore: suppressions);
    }

    private static PullRequestSynchronizationRequest CreateRequest(
        PullRequestActivationSource activationSource,
        string summaryLabel,
        string headSha)
    {
        return new PullRequestSynchronizationRequest
        {
            ActivationSource = activationSource,
            SummaryLabel = summaryLabel,
            ClientId = ClientId,
            ProviderScopePath = "https://dev.azure.com/org",
            ProviderProjectKey = "project",
            RepositoryId = "repo-1",
            PullRequestId = 42,
            PullRequestStatus = PrStatus.Active,
            CandidateIterationId = 7,
            ReviewRevision = new ReviewRevision(headSha, "base-sha", "start-sha", "provider-revision", "patch-identity"),
            Provider = ScmProvider.AzureDevOps,
            AllowUnchangedResubmission = activationSource == PullRequestActivationSource.Manual,
        };
    }
}
