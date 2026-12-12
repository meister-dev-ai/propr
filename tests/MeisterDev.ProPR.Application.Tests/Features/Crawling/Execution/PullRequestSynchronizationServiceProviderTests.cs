// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Services;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Crawling.Execution;

public sealed class PullRequestSynchronizationServiceProviderTests
{
    private static readonly Guid ClientId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid ReviewerId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public async Task SynchronizeAsync_WithNormalizedGitHubContext_QueuesReviewJobWithProviderNeutralMetadata()
    {
        var jobs = Substitute.For<IJobRepository>();
        jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns([]);
        jobs.FindActiveJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.FindCompletedJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(new TryAddReviewJobResult(true, null, 0));

        var sut = new PullRequestSynchronizationService(
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
            jobs,
            NullLogger<PullRequestSynchronizationService>.Instance);

        var outcome = await sut.SynchronizeAsync(
            CreateGitHubRequest(PullRequestActivationSource.Webhook, "pull request updated") with
            {
                CandidateIterationId = 11,
            });

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        Assert.Equal(PullRequestSynchronizationLifecycleDecision.None, outcome.LifecycleDecision);
        Assert.Contains(
            outcome.ActionSummaries,
            summary => summary.Contains("Submitted review intake job", StringComparison.OrdinalIgnoreCase));

        await jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(job =>
                    job.Provider == ScmProvider.GitHub &&
                    job.HostBaseUrl == "https://github.com" &&
                    job.RepositoryId == "repo-gh-1" &&
                    job.RepositoryOwnerOrNamespace == "acme" &&
                    job.RepositoryProjectPath == "acme/propr" &&
                    job.ExternalCodeReviewId == "42" &&
                    job.CodeReviewPlatformKind == CodeReviewPlatformKind.PullRequest &&
                    job.RevisionHeadSha == "head-sha" &&
                    job.RevisionBaseSha == "base-sha" &&
                    job.RevisionStartSha == "start-sha" &&
                    job.ProviderRevisionId == "revision-1" &&
                    job.ReviewPatchIdentity == "patch-1"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SynchronizeAsync_WithNormalizedGitHubContext_PreservesThreadMemoryTransitions()
    {
        var jobs = Substitute.For<IJobRepository>();
        var threadStatusFetcher = Substitute.For<IReviewerThreadStatusFetcher>();
        var threadMemoryService = Substitute.For<IThreadMemoryService>();
        var scanRepository = Substitute.For<IReviewPrScanRepository>();

        jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns([]);

        jobs.FindActiveJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.FindCompletedJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(new TryAddReviewJobResult(true, null, 0));

        var scan = new ReviewPrScan(Guid.NewGuid(), ClientId, "https://provider.example", "project", "repo-gh-1", 42, "11");
        scan.Threads.Add(
            new ReviewPrScanThread
            {
                ReviewPrScanId = scan.Id,
                ThreadId = "17",
                LastSeenReplyCount = 0,
                LastSeenStatus = "Active",
            });

        scanRepository.GetAsync(ClientId, Arg.Any<string>(), Arg.Any<string>(), "repo-gh-1", 42, Arg.Any<CancellationToken>())
            .Returns(scan);
        threadStatusFetcher.GetReviewerThreadStatusesAsync(
                "https://dev.azure.com/org",
                "project",
                "repo-gh-1",
                42,
                Arg.Any<ThreadOwnershipResolver>(),
                ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new PrThreadStatusEntry("17", "Fixed", "/src/file.ts", "Bot: comment\nUser: reply", 1),
            ]);

        var sut = new PullRequestSynchronizationService(
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
            jobs,
            NullLogger<PullRequestSynchronizationService>.Instance,
            threadStatusFetcher: threadStatusFetcher,
            threadMemoryService: threadMemoryService,
            prScanRepository: scanRepository);

        var outcome = await sut.SynchronizeAsync(
            CreateGitHubRequest(PullRequestActivationSource.Webhook, "pull request updated") with
            {
                CandidateIterationId = 11,
                RequestedReviewerIdentity =
                new ReviewerIdentity(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com"),
                    ReviewerId.ToString("D"),
                    "meister-dev-bot",
                    "Meister Dev Bot",
                    true),
            });

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);

        await threadMemoryService.Received(1)
            .HandleThreadResolvedAsync(
                Arg.Is<ThreadResolvedDomainEvent>(evt =>
                    evt.ClientId == ClientId &&
                    evt.RepositoryId == "repo-gh-1" &&
                    evt.PullRequestId == 42 &&
                    evt.ThreadId == "17"),
                Arg.Any<CancellationToken>());
        await scanRepository.Received(1)
            .SetLastSeenStatusesAsync(
                ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                "repo-gh-1",
                42,
                Arg.Is<IReadOnlyDictionary<string, string?>>(statuses =>
                    statuses.Count == 1 && statuses["17"] == "Fixed"),
                Arg.Any<CancellationToken>());
        await jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(job =>
                    job.Provider == ScmProvider.GitHub &&
                    job.RevisionHeadSha == "head-sha" &&
                    job.RevisionBaseSha == "base-sha"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SynchronizeAsync_WithMatchingProviderRevisionAndNoReplies_SkipsReviewWork()
    {
        var jobs = Substitute.For<IJobRepository>();
        var threadStatusFetcher = Substitute.For<IReviewerThreadStatusFetcher>();
        var scanRepository = Substitute.For<IReviewPrScanRepository>();

        jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns([]);

        jobs.FindActiveJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.FindCompletedJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);

        scanRepository.GetAsync(ClientId, Arg.Any<string>(), Arg.Any<string>(), "repo-gh-1", 42, Arg.Any<CancellationToken>())
            .Returns(new ReviewPrScan(Guid.NewGuid(), ClientId, "https://provider.example", "project", "repo-gh-1", 42, "revision-1"));
        threadStatusFetcher.GetReviewerThreadStatusesAsync(
                "https://dev.azure.com/org",
                "project",
                "repo-gh-1",
                42,
                Arg.Any<ThreadOwnershipResolver>(),
                ClientId,
                Arg.Any<CancellationToken>())
            .Returns([]);

        var sut = new PullRequestSynchronizationService(
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
            jobs,
            NullLogger<PullRequestSynchronizationService>.Instance,
            threadStatusFetcher: threadStatusFetcher,
            prScanRepository: scanRepository);

        var outcome = await sut.SynchronizeAsync(
            CreateGitHubRequest(PullRequestActivationSource.Webhook, "pull request updated") with
            {
                CandidateIterationId = 11,
                RequestedReviewerIdentity =
                new ReviewerIdentity(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com"),
                    ReviewerId.ToString("D"),
                    "meister-dev-bot",
                    "Meister Dev Bot",
                    true),
            });

        Assert.Equal(PullRequestSynchronizationReviewDecision.NoReviewChanges, outcome.ReviewDecision);
        await jobs.DidNotReceive().AddAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SynchronizeAsync_WithoutTriggerReviewer_ChecksProviderThreadsWithoutResolvingAReviewerIdentity()
    {
        // The expectation that no reviewer identity is resolved here is the deliberate narrowing, not a
        // regression. Which threads are ProPR's is answered by posted-comment provenance and the identity
        // the provider adapter's own connection authenticates as; a reviewer identity resolved up here
        // decided nothing, and the pass no longer asks for one.

        var jobs = Substitute.For<IJobRepository>();
        var threadStatusFetcher = Substitute.For<IReviewerThreadStatusFetcher>();
        var threadMemoryService = Substitute.For<IThreadMemoryService>();
        var scanRepository = Substitute.For<IReviewPrScanRepository>();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var effectiveReviewer = new ReviewerIdentity(host, "propr-review[bot]", "propr-review[bot]", "ProPR Review", true);

        jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns([]);
        jobs.FindActiveJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.FindCompletedJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(new TryAddReviewJobResult(true, null, 0));

        // The watermark holds the revision key the last pass ran at, which for a provider-neutral revision is the
        // provider revision id rather than the iteration id.
        var scan = new ReviewPrScan(Guid.NewGuid(), ClientId, "https://provider.example", "project", "repo-gh-1", 42, "revision-1");
        scan.Threads.Add(
            new ReviewPrScanThread
            {
                ReviewPrScanId = scan.Id,
                ThreadId = "17",
                LastSeenReplyCount = 0,
                LastSeenStatus = "Active",
            });

        clientRegistry.GetEffectiveReviewerIdentityAsync(ClientId, host, Arg.Any<CancellationToken>())
            .Returns(effectiveReviewer);
        scanRepository.GetAsync(ClientId, Arg.Any<string>(), Arg.Any<string>(), "repo-gh-1", 42, Arg.Any<CancellationToken>())
            .Returns(scan);
        threadStatusFetcher.GetReviewerThreadStatusesAsync(
                "https://dev.azure.com/org",
                "project",
                "repo-gh-1",
                42,
                Arg.Any<ThreadOwnershipResolver>(),
                ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new PrThreadStatusEntry("17", "Fixed", "/src/file.ts", "Bot: comment\nUser: reply", 1),
            ]);

        var sut = new PullRequestSynchronizationService(
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
            jobs,
            NullLogger<PullRequestSynchronizationService>.Instance,
            threadStatusFetcher: threadStatusFetcher,
            threadMemoryService: threadMemoryService,
            prScanRepository: scanRepository,
            clientRegistry: clientRegistry);

        var outcome = await sut.SynchronizeAsync(
            CreateGitHubRequest(PullRequestActivationSource.Webhook, "pull request updated") with
            {
                CandidateIterationId = 11,
                RequestedReviewerIdentity = null,
            });

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        await clientRegistry.DidNotReceive()
            .GetEffectiveReviewerIdentityAsync(ClientId, host, Arg.Any<CancellationToken>());
        await threadStatusFetcher.Received(1)
            .GetReviewerThreadStatusesAsync(
                "https://dev.azure.com/org",
                "project",
                "repo-gh-1",
                42,
                Arg.Any<ThreadOwnershipResolver>(),
                ClientId,
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SynchronizeAsync_WithSupersededActiveProviderRevision_CancelsOlderJobBeforeQueueing()
    {
        var jobs = Substitute.For<IJobRepository>();
        var existingJob = new ReviewJob(
            Guid.NewGuid(),
            ClientId,
            "https://dev.azure.com/org",
            "project",
            "repo-gh-1",
            42,
            10)
        {
            Status = JobStatus.Processing,
        };
        var request = CreateGitHubRequest(PullRequestActivationSource.Webhook, "pull request updated") with
        {
            CandidateIterationId = 11,
        };
        var codeReview = Assert.IsType<CodeReviewRef>(request.CodeReview);

        existingJob.SetProviderReviewContext(codeReview);
        existingJob.SetReviewRevision(new ReviewRevision("old-head-sha", "base-sha", "start-sha", "revision-0", "patch-0"));

        jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns([existingJob]);
        jobs.FindActiveJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.FindCompletedJob(ClientId, "https://dev.azure.com/org", "project", "repo-gh-1", 42, 11)
            .Returns((ReviewJob?)null);
        jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(new TryAddReviewJobResult(true, null, 0));

        var sut = new PullRequestSynchronizationService(
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
            jobs,
            NullLogger<PullRequestSynchronizationService>.Instance);

        var outcome = await sut.SynchronizeAsync(request);

        Assert.Equal(PullRequestSynchronizationReviewDecision.Submitted, outcome.ReviewDecision);
        Assert.Equal(PullRequestSynchronizationLifecycleDecision.CancelledActiveJobs, outcome.LifecycleDecision);
        Assert.Contains(
            outcome.ActionSummaries,
            summary => summary.Contains(
                "Cancelled 1 superseded active review job",
                StringComparison.OrdinalIgnoreCase));
        await jobs.Received(1).SetSupersededAsync(existingJob.Id, Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetCancelledAsync(existingJob.Id, Arg.Any<CancellationToken>());
        await jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(job =>
                    job.Provider == ScmProvider.GitHub &&
                    job.ProviderRevisionId == "revision-1"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SynchronizeAsync_WithAlternateRepositoryIdShapeOnExistingJob_TreatsItAsDuplicate()
    {
        var jobs = Substitute.For<IJobRepository>();
        var existingJob = new ReviewJob(
            Guid.NewGuid(),
            ClientId,
            "https://dev.azure.com/org",
            "project",
            "101",
            42,
            11)
        {
            Status = JobStatus.Processing,
        };
        existingJob.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(new ProviderHostRef(ScmProvider.GitHub, "https://github.com"), "101", "acme", "acme/propr"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                42));
        existingJob.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1"));

        jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns([existingJob]);

        var sut = new PullRequestSynchronizationService(
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
            jobs,
            NullLogger<PullRequestSynchronizationService>.Instance);

        var outcome = await sut.SynchronizeAsync(
            CreateGitHubRequest(PullRequestActivationSource.Webhook, "pull request updated") with
            {
                RepositoryId = "acme/propr",
                Repository = new RepositoryRef(new ProviderHostRef(ScmProvider.GitHub, "https://github.com"), "acme/propr", "acme", "acme/propr"),
                CodeReview = new CodeReviewRef(
                    new RepositoryRef(new ProviderHostRef(ScmProvider.GitHub, "https://github.com"), "acme/propr", "acme", "acme/propr"),
                    CodeReviewPlatformKind.PullRequest,
                    "42",
                    42),
                CandidateIterationId = 11,
            });

        Assert.Equal(PullRequestSynchronizationReviewDecision.DuplicateActiveJob, outcome.ReviewDecision);
        await jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
    }

    private static PullRequestSynchronizationRequest CreateGitHubRequest(
        PullRequestActivationSource activationSource,
        string summaryLabel)
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var repository = new RepositoryRef(host, "repo-gh-1", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1");

        return new PullRequestSynchronizationRequest
        {
            ActivationSource = activationSource,
            SummaryLabel = summaryLabel,
            ClientId = ClientId,
            ProviderScopePath = "https://dev.azure.com/org",
            ProviderProjectKey = "project",
            RepositoryId = "repo-gh-1",
            PullRequestId = 42,
            PullRequestStatus = PrStatus.Active,
            Provider = ScmProvider.GitHub,
            Host = host,
            Repository = repository,
            CodeReview = review,
            ReviewRevision = revision,
            ReviewState = CodeReviewState.Open,
            RequestedReviewerIdentity =
                new ReviewerIdentity(host, "user-1", "meister-dev-bot", "Meister Dev Bot", true),
        };
    }
}
