// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Application.Tests.Features.Crawling.Execution;

/// <summary>
///     The automatic passes after a stopped review job, run against the in-memory job repository and suppression store
///     so that the status filters of the repository take part.
/// </summary>
public sealed class PullRequestSynchronizationServiceStoppedJobTests
{
    private static readonly Guid ClientId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string OrganizationUrl = "https://dev.azure.com/org";

    private static readonly PullRequestReviewSuppressionKey Key = new(ClientId, OrganizationUrl, "project", "repo-1", 42);

    // A stopped job reviewed nothing, so it does not count as the first review of a client that reviews only the
    // first increment, and the next push is reviewed.
    [Fact]
    public async Task SynchronizeAsync_FirstIncrementClientWithAStoppedJobAtAnEarlierHead_QueuesTheNewHead()
    {
        var jobs = new InMemoryReviewJobRepository(LocalScmPolicies.Policies);
        var stopped = await AddJobAsync(jobs, "head-a");
        await jobs.SetStoppedAsync(stopped.Id);
        var sut = CreateService(jobs, new InMemoryPullRequestReviewSuppressionStore(), reviewEveryIncrement: false);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Webhook, "pull request updated", "head-b"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        Assert.Contains(jobs.GetAllForClient(ClientId), job => job.ReviewRevisionReference?.HeadSha == "head-b");
    }

    [Fact]
    public async Task SynchronizeAsync_FirstIncrementClientWithACompletedJobAtAnEarlierHead_SkipsTheNewHead()
    {
        var jobs = new InMemoryReviewJobRepository(LocalScmPolicies.Policies);
        var completed = await AddJobAsync(jobs, "head-a");
        await jobs.SetResultAsync(completed.Id, new ReviewResult("summary", []));
        var sut = CreateService(jobs, new InMemoryPullRequestReviewSuppressionStore(), reviewEveryIncrement: false);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Webhook, "pull request updated", "head-b"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.SubsequentIncrementSkipped, outcome.ReviewDecision);
        Assert.DoesNotContain(jobs.GetAllForClient(ClientId), job => job.ReviewRevisionReference?.HeadSha == "head-b");
    }

    // No same-revision guard counts a stopped job, so the pause of the pull request is what keeps the stopped head
    // from being queued again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SynchronizeAsync_StoppedJobAtThisHeadWhileThePauseHolds_QueuesNothing(bool reviewEveryIncrement)
    {
        var jobs = new InMemoryReviewJobRepository(LocalScmPolicies.Policies);
        var stopped = await AddJobAsync(jobs, "head-a");
        await jobs.SetStoppedAsync(stopped.Id);
        var suppressions = new InMemoryPullRequestReviewSuppressionStore();
        await suppressions.SuppressAsync(new PullRequestReviewSuppression(Key, "head-a", Guid.NewGuid(), DateTimeOffset.UtcNow));
        var sut = CreateService(jobs, suppressions, reviewEveryIncrement);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Crawl, "crawl discovery", "head-a"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.AutomaticReviewsSuppressed, outcome.ReviewDecision);
        Assert.Single(jobs.GetAllForClient(ClientId));
    }

    // The stop of a single job by a client administrator writes no pause. The job stays stopped, and the next
    // automatic pass at the same head queues a new job; blocking the pull request is the way to prevent that.
    [Fact]
    public async Task SynchronizeAsync_StoppedJobAtThisHeadWithoutAPause_QueuesANewJob()
    {
        var jobs = new InMemoryReviewJobRepository(LocalScmPolicies.Policies);
        var stopped = await AddJobAsync(jobs, "head-a");
        await jobs.SetStoppedAsync(stopped.Id);
        var sut = CreateService(jobs, new InMemoryPullRequestReviewSuppressionStore(), reviewEveryIncrement: true);

        var outcome = await sut.SynchronizeAsync(CreateRequest(PullRequestActivationSource.Crawl, "crawl discovery", "head-a"));

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        Assert.Equal(JobStatus.Stopped, jobs.GetById(stopped.Id)!.Status);
        Assert.Equal(2, jobs.GetAllForClient(ClientId).Count);
    }

    private static async Task<ReviewJob> AddJobAsync(InMemoryReviewJobRepository jobs, string headSha)
    {
        var job = new ReviewJob(Guid.NewGuid(), ClientId, OrganizationUrl, "project", "repo-1", 42, 7);
        job.SetReviewRevision(Revision(headSha));
        await jobs.AddAsync(job);
        return job;
    }

    private static ReviewRevision Revision(string headSha) =>
        new(headSha, "base-sha", "start-sha", $"provider-{headSha}", $"patch-{headSha}");

    private static PullRequestSynchronizationService CreateService(
        IJobRepository jobs,
        IPullRequestReviewSuppressionStore suppressions,
        bool reviewEveryIncrement)
    {
        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.ReviewSettings().WithBehaviour(behaviour => behaviour with { ReviewEveryIncrementEnabled = reviewEveryIncrement });
        clientRegistry.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 5));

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
            ProviderScopePath = OrganizationUrl,
            ProviderProjectKey = "project",
            RepositoryId = "repo-1",
            PullRequestId = 42,
            PullRequestStatus = PrStatus.Active,
            CandidateIterationId = 7,
            ReviewRevision = Revision(headSha),
            Provider = ScmProvider.AzureDevOps,
        };
    }
}
