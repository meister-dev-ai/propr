// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Intake.Commands;

public sealed class SubmitReviewJobHandlerTests
{
    private static readonly Guid ClientId = Guid.NewGuid();

    private static SubmitReviewJobRequestDto CreateRequest()
    {
        return new SubmitReviewJobRequestDto(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            42,
            3) { Provider = MeisterDev.ProPR.Domain.Enums.ScmProvider.AzureDevOps };
    }

    private static SubmitReviewJobRequestDto CreateGitHubRequest()
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.example.com");
        var repository = new RepositoryRef(host, "repo-gh-1", "acme", "acme/propr");

        return new SubmitReviewJobRequestDto(
            host.HostBaseUrl,
            repository.OwnerOrNamespace,
            repository.ExternalRepositoryId,
            42,
            1)
        {
            Provider = ScmProvider.GitHub,
            Host = host,
            Repository = repository,
            CodeReview = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42),
            ReviewRevision = new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1"),
        };
    }

    [Fact]
    public async Task HandleAsync_WhenPullRequestBlocked_ReturnsBlockedWithoutCreatingJob()
    {
        var request = CreateRequest();
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        store.FindActiveJobAsync(ClientId, request, Arg.Any<CancellationToken>()).Returns((ReviewJob?)null);
        var blockStore = Substitute.For<IBlockedPullRequestStore>();
        blockStore.IsBlockedAsync(
                ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                Arg.Any<CancellationToken>())
            .Returns(true);

        var sut = new SubmitReviewJobHandler(
            store,
            queue,
            NullLogger<SubmitReviewJobHandler>.Instance,
            blockedPullRequestStore: blockStore);

        var result = await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        Assert.True(result.IsBlocked);
        Assert.False(result.IsDuplicate);
        await store.DidNotReceive()
            .CreatePendingJobAsync(Arg.Any<Guid>(), Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>());
        await queue.DidNotReceive().EnqueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_ExistingActiveJob_ReturnsDuplicateWithoutQueueing()
    {
        var request = CreateRequest();
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var existingJob = new ReviewJob(
            Guid.NewGuid(),
            ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            request.IterationId);
        store.FindActiveJobAsync(ClientId, request, Arg.Any<CancellationToken>())
            .Returns(existingJob);

        var sut = new SubmitReviewJobHandler(store, queue, NullLogger<SubmitReviewJobHandler>.Instance);

        var result = await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        Assert.True(result.IsDuplicate);
        Assert.Equal(existingJob.Id, result.JobId);
        await store.DidNotReceive()
            .CreatePendingJobAsync(Arg.Any<Guid>(), Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>());
        await queue.DidNotReceive().EnqueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_NewJob_CreatesQueuesAndUpdatesPrContext()
    {
        var request = CreateRequest();
        var createdJob = new ReviewJob(
            Guid.NewGuid(),
            ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            request.IterationId);
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var pullRequestFetcher = Substitute.For<IPullRequestFetcher>();

        store.FindActiveJobAsync(ClientId, request, Arg.Any<CancellationToken>())
            .Returns((ReviewJob?)null);
        store.CreatePendingJobAsync(
                ClientId,
                Arg.Is<SubmitReviewJobRequestDto>(candidate =>
                    candidate.ProviderScopePath == request.ProviderScopePath
                    && candidate.ProviderProjectKey == request.ProviderProjectKey
                    && candidate.RepositoryId == request.RepositoryId
                    && candidate.PullRequestId == request.PullRequestId
                    && candidate.IterationId == request.IterationId
                    && candidate.ResolvedReviewPipelineProfileId == ReviewPipelineProfileCatalog.FileByFileBalancedProfileId),
                Arg.Any<CancellationToken>())
            .Returns(createdJob);
        pullRequestFetcher.FetchAsync(
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                request.IterationId,
                null,
                ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequest(
                    request.ProviderScopePath,
                    request.ProviderProjectKey,
                    request.RepositoryId,
                    "repo-display",
                    request.PullRequestId,
                    request.IterationId,
                    "Add feature",
                    null,
                    "refs/heads/feature/x",
                    "refs/heads/main",
                    []));

        var sut = new SubmitReviewJobHandler(
            store,
            queue,
            NullLogger<SubmitReviewJobHandler>.Instance,
            pullRequestFetcher);

        var result = await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        Assert.False(result.IsDuplicate);
        Assert.Equal(createdJob.Id, result.JobId);
        await store.Received(1).CreatePendingJobAsync(
            ClientId,
            Arg.Is<SubmitReviewJobRequestDto>(candidate =>
                candidate.ProviderScopePath == request.ProviderScopePath
                && candidate.ProviderProjectKey == request.ProviderProjectKey
                && candidate.RepositoryId == request.RepositoryId
                && candidate.PullRequestId == request.PullRequestId
                && candidate.IterationId == request.IterationId
                && candidate.ResolvedReviewPipelineProfileId == ReviewPipelineProfileCatalog.FileByFileBalancedProfileId),
            Arg.Any<CancellationToken>());
        await queue.Received(1).EnqueueAsync(createdJob.Id, Arg.Any<CancellationToken>());
        await store.Received(1)
            .UpdatePrContextAsync(
                createdJob.Id,
                "Add feature",
                "repo-display",
                "refs/heads/feature/x",
                "refs/heads/main",
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_PullRequestContextFailure_StillReturnsAcceptedResult()
    {
        var request = CreateRequest();
        var createdJob = new ReviewJob(
            Guid.NewGuid(),
            ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            request.IterationId);
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var pullRequestFetcher = Substitute.For<IPullRequestFetcher>();

        store.FindActiveJobAsync(ClientId, request, Arg.Any<CancellationToken>())
            .Returns((ReviewJob?)null);
        store.CreatePendingJobAsync(
                ClientId,
                Arg.Is<SubmitReviewJobRequestDto>(candidate =>
                    candidate.ProviderScopePath == request.ProviderScopePath
                    && candidate.ProviderProjectKey == request.ProviderProjectKey
                    && candidate.RepositoryId == request.RepositoryId
                    && candidate.PullRequestId == request.PullRequestId
                    && candidate.IterationId == request.IterationId
                    && candidate.ResolvedReviewPipelineProfileId == ReviewPipelineProfileCatalog.FileByFileBalancedProfileId),
                Arg.Any<CancellationToken>())
            .Returns(createdJob);
        pullRequestFetcher.FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<PullRequest>>(_ => throw new InvalidOperationException("ADO unavailable"));

        var sut = new SubmitReviewJobHandler(
            store,
            queue,
            NullLogger<SubmitReviewJobHandler>.Instance,
            pullRequestFetcher);

        var result = await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        Assert.False(result.IsDuplicate);
        Assert.Equal(createdJob.Id, result.JobId);
        await queue.Received(1).EnqueueAsync(createdJob.Id, Arg.Any<CancellationToken>());
        await store.DidNotReceive()
            .UpdatePrContextAsync(
                Arg.Any<Guid>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_ProviderNeutralRequest_DeduplicatesUsingNormalizedReviewContext()
    {
        var request = CreateGitHubRequest();
        var existingJob = new ReviewJob(
            Guid.NewGuid(),
            ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            request.IterationId);
        existingJob.SetProviderReviewContext(request.CodeReview!);
        existingJob.SetReviewRevision(request.ReviewRevision);

        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        store.FindActiveJobAsync(ClientId, request, Arg.Any<CancellationToken>()).Returns(existingJob);

        var sut = new SubmitReviewJobHandler(store, queue, NullLogger<SubmitReviewJobHandler>.Instance);

        var result = await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        Assert.True(result.IsDuplicate);
        Assert.Equal(existingJob.Id, result.JobId);
        await queue.DidNotReceive().EnqueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_ClientDefaultFileByFileProfile_SnapshotsConfiguredProfileId()
    {
        var request = CreateRequest();
        var createdJob = new ReviewJob(
            Guid.NewGuid(),
            ClientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            request.IterationId);
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var clientRegistry = Substitute.For<IClientRegistry>();

        store.FindActiveJobAsync(ClientId, request, Arg.Any<CancellationToken>())
            .Returns((ReviewJob?)null);
        store.CreatePendingJobAsync(
                ClientId,
                Arg.Is<SubmitReviewJobRequestDto>(candidate =>
                    candidate.ResolvedReviewPipelineProfileId == ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId),
                Arg.Any<CancellationToken>())
            .Returns(createdJob);
        clientRegistry.ReviewSettings().WithBehaviour(behaviour =>
            behaviour with { DefaultReviewPipelineProfileId = ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId });

        var sut = new SubmitReviewJobHandler(
            store,
            queue,
            NullLogger<SubmitReviewJobHandler>.Instance,
            null,
            clientRegistry);

        var result = await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        Assert.False(result.IsDuplicate);
        await queue.Received(1).EnqueueAsync(createdJob.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_NewJob_SnapshotsClientFileReviewGrouping()
    {
        var request = CreateRequest();
        var createdJob = new ReviewJob(
            Guid.NewGuid(), ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId,
            request.PullRequestId, request.IterationId);
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var grouping = new FileReviewGroupingSettings(true, 12_000);
        clientRegistry.ReviewSettings().WithGrouping(grouping);
        store.CreatePendingJobAsync(ClientId, Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(createdJob);

        var sut = new SubmitReviewJobHandler(store, queue, NullLogger<SubmitReviewJobHandler>.Instance, clientRegistry: clientRegistry);

        await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        await store.Received(1).CreatePendingJobAsync(
            ClientId,
            Arg.Is<SubmitReviewJobRequestDto>(candidate => candidate.ResolvedFileReviewGrouping == grouping),
            Arg.Any<CancellationToken>());
    }

    // The pipeline profile and the grouping come from one read of the settings, so a change between two reads cannot
    // give the job a profile from one state of the client and a grouping from another.
    [Fact]
    public async Task HandleAsync_NewJob_TakesTheProfileAndTheGroupingFromOneReadOfTheSettings()
    {
        var request = CreateRequest();
        var createdJob = new ReviewJob(
            Guid.NewGuid(), ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId,
            request.PullRequestId, request.IterationId);
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var first = clientRegistry.ReviewSettings().Settings with
        {
            Behaviour = clientRegistry.ReviewSettings().Settings.Behaviour with
            {
                DefaultReviewPipelineProfileId = ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId,
            },
            Grouping = new FileReviewGroupingSettings(true, 12_000),
        };
        clientRegistry.GetReviewSettingsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(
            first,
            first with
            {
                Behaviour = first.Behaviour with { DefaultReviewPipelineProfileId = null },
                Grouping = new FileReviewGroupingSettings(false, 4_000),
            });
        store.CreatePendingJobAsync(ClientId, Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(createdJob);

        var sut = new SubmitReviewJobHandler(store, queue, NullLogger<SubmitReviewJobHandler>.Instance, clientRegistry: clientRegistry);

        await sut.HandleAsync(new SubmitReviewJobCommand(ClientId, request));

        await store.Received(1).CreatePendingJobAsync(
            ClientId,
            Arg.Is<SubmitReviewJobRequestDto>(candidate =>
                candidate.ResolvedReviewPipelineProfileId == ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId
                && candidate.ResolvedFileReviewGrouping == first.Grouping),
            Arg.Any<CancellationToken>());
        await clientRegistry.Received(1).GetReviewSettingsAsync(ClientId, Arg.Any<CancellationToken>());
    }
}
