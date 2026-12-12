// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Dtos;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Webhooks;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Crawling.Webhooks;

public sealed class WebhookReviewActivationServiceTests
{
    [Fact]
    public async Task NativeActivationPropagatesIterationLookupCancellationBeforeIntake()
    {
        var configuration = CreateConfiguration();
        var delivery = CreateDelivery();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var resolver = Substitute.For<IPullRequestIterationResolver>();
        var failure = new OperationCanceledException(cancellation.Token);
        resolver.GetLatestIterationIdAsync(
                configuration.ClientId, configuration.OrganizationUrl,
                configuration.ProjectId, delivery.RepositoryId, delivery.PullRequestId, cancellation.Token)
            .Returns(Task.FromException<int>(failure));
        var store = Substitute.For<IReviewJobIntakeStore>();
        var service = new WebhookReviewActivationService(
            resolver,
            new SubmitReviewJobHandler(store, Substitute.For<IReviewExecutionQueue>(), NullLogger<SubmitReviewJobHandler>.Instance),
            NullLogger<WebhookReviewActivationService>.Instance);

        Assert.Same(
            failure, await Assert.ThrowsAsync<OperationCanceledException>(() =>
                service.ActivateAsync(configuration, delivery, new WebhookEventClassification(WebhookEventKind.PullRequestCreated), cancellation.Token)));
        await store.DidNotReceiveWithAnyArgs().CreatePendingJobAsync(default, default!);
    }

    [Theory]
    [InlineData(typeof(WebhookReviewActivationService))]
    [InlineData(typeof(WebhookReviewLifecycleSyncService))]
    public void NativeWebhookCompatibilityImplementationsBelongToInfrastructure(Type implementation)
    {
        Assert.Equal("MeisterDev.ProPR.Infrastructure", implementation.Assembly.GetName().Name);
        Assert.StartsWith("MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.", implementation.Namespace);
    }

    [Fact]
    public async Task ActivateAsync_CreatedEvent_SubmitsReviewJobForLatestIteration()
    {
        var configuration = CreateConfiguration();
        var delivery = CreateDelivery();
        var iterationResolver = Substitute.For<IPullRequestIterationResolver>();
        var intakeStore = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var createdJob = new ReviewJob(
            Guid.NewGuid(),
            configuration.ClientId,
            configuration.OrganizationUrl,
            configuration.ProjectId,
            delivery.RepositoryId,
            delivery.PullRequestId,
            7);

        iterationResolver.GetLatestIterationIdAsync(
                configuration.ClientId,
                configuration.OrganizationUrl,
                configuration.ProjectId,
                delivery.RepositoryId,
                delivery.PullRequestId,
                Arg.Any<CancellationToken>())
            .Returns(7);
        intakeStore.FindActiveJobAsync(
                configuration.ClientId,
                Arg.Is<SubmitReviewJobRequestDto>(request =>
                    request.ProviderScopePath == configuration.OrganizationUrl
                    && request.ProviderProjectKey == configuration.ProjectId
                    && request.RepositoryId == delivery.RepositoryId
                    && request.PullRequestId == delivery.PullRequestId
                    && request.IterationId == 7),
                Arg.Any<CancellationToken>())
            .Returns((ReviewJob?)null);
        intakeStore.CreatePendingJobAsync(
                configuration.ClientId,
                Arg.Is<SubmitReviewJobRequestDto>(request =>
                    request.ProviderScopePath == configuration.OrganizationUrl &&
                    request.ProviderProjectKey == configuration.ProjectId &&
                    request.RepositoryId == delivery.RepositoryId &&
                    request.PullRequestId == delivery.PullRequestId &&
                    request.IterationId == 7 &&
                    request.ReviewTemperature == configuration.ReviewTemperature),
                Arg.Any<CancellationToken>())
            .Returns(createdJob);

        var submitHandler = new SubmitReviewJobHandler(intakeStore, queue, NullLogger<SubmitReviewJobHandler>.Instance);
        var sut = new WebhookReviewActivationService(
            iterationResolver,
            submitHandler,
            NullLogger<WebhookReviewActivationService>.Instance);

        var actionSummaries = await sut.ActivateAsync(
            configuration,
            delivery,
            new WebhookEventClassification(WebhookEventKind.PullRequestCreated),
            CancellationToken.None);

        await iterationResolver.Received(1)
            .GetLatestIterationIdAsync(
                configuration.ClientId,
                configuration.OrganizationUrl,
                configuration.ProjectId,
                delivery.RepositoryId,
                delivery.PullRequestId,
                Arg.Any<CancellationToken>());
        await intakeStore.Received(1)
            .CreatePendingJobAsync(
                configuration.ClientId,
                Arg.Any<SubmitReviewJobRequestDto>(),
                Arg.Any<CancellationToken>());
        await queue.Received(1).EnqueueAsync(createdJob.Id, Arg.Any<CancellationToken>());
        Assert.Contains(
            actionSummaries,
            summary => summary.Contains("Submitted review intake job", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            actionSummaries,
            summary => summary.Contains("pull request created", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ActivateAsync_DuplicateSubmission_ReturnsDuplicateActionSummary()
    {
        var configuration = CreateConfiguration();
        var delivery = CreateDelivery();
        var iterationResolver = Substitute.For<IPullRequestIterationResolver>();
        var intakeStore = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var existingJob = new ReviewJob(
            Guid.NewGuid(),
            configuration.ClientId,
            configuration.OrganizationUrl,
            configuration.ProjectId,
            delivery.RepositoryId,
            delivery.PullRequestId,
            7)
        {
            Status = JobStatus.Pending,
        };

        iterationResolver.GetLatestIterationIdAsync(
                configuration.ClientId,
                configuration.OrganizationUrl,
                configuration.ProjectId,
                delivery.RepositoryId,
                delivery.PullRequestId,
                Arg.Any<CancellationToken>())
            .Returns(7);
        intakeStore.FindActiveJobAsync(
                configuration.ClientId,
                Arg.Is<SubmitReviewJobRequestDto>(request =>
                    request.ProviderScopePath == configuration.OrganizationUrl
                    && request.ProviderProjectKey == configuration.ProjectId
                    && request.RepositoryId == delivery.RepositoryId
                    && request.PullRequestId == delivery.PullRequestId
                    && request.IterationId == 7),
                Arg.Any<CancellationToken>())
            .Returns(existingJob);

        var submitHandler = new SubmitReviewJobHandler(intakeStore, queue, NullLogger<SubmitReviewJobHandler>.Instance);
        var sut = new WebhookReviewActivationService(
            iterationResolver,
            submitHandler,
            NullLogger<WebhookReviewActivationService>.Instance);

        var actionSummaries = await sut.ActivateAsync(
            configuration,
            delivery,
            new WebhookEventClassification(WebhookEventKind.PullRequestUpdated),
            CancellationToken.None);

        await intakeStore.DidNotReceive()
            .CreatePendingJobAsync(Arg.Any<Guid>(), Arg.Any<SubmitReviewJobRequestDto>(), Arg.Any<CancellationToken>());
        await queue.DidNotReceive().EnqueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        Assert.Contains(
            actionSummaries,
            summary => summary.Contains("Skipped duplicate active job", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            actionSummaries,
            summary => summary.Contains("pull request updated", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ActivateAsync_ReviewerAssignment_UsesReviewerAssignmentActionSummary()
    {
        var configuration = CreateConfiguration();
        var delivery = CreateDelivery([Guid.Parse("11111111-1111-1111-1111-111111111111")]);
        var iterationResolver = Substitute.For<IPullRequestIterationResolver>();
        var intakeStore = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var createdJob = new ReviewJob(
            Guid.NewGuid(),
            configuration.ClientId,
            configuration.OrganizationUrl,
            configuration.ProjectId,
            delivery.RepositoryId,
            delivery.PullRequestId,
            9);

        iterationResolver.GetLatestIterationIdAsync(
                configuration.ClientId,
                configuration.OrganizationUrl,
                configuration.ProjectId,
                delivery.RepositoryId,
                delivery.PullRequestId,
                Arg.Any<CancellationToken>())
            .Returns(9);
        intakeStore.FindActiveJobAsync(
                configuration.ClientId,
                Arg.Is<SubmitReviewJobRequestDto>(request =>
                    request.ProviderScopePath == configuration.OrganizationUrl
                    && request.ProviderProjectKey == configuration.ProjectId
                    && request.RepositoryId == delivery.RepositoryId
                    && request.PullRequestId == delivery.PullRequestId
                    && request.IterationId == 9),
                Arg.Any<CancellationToken>())
            .Returns((ReviewJob?)null);
        intakeStore.CreatePendingJobAsync(
                configuration.ClientId,
                Arg.Any<SubmitReviewJobRequestDto>(),
                Arg.Any<CancellationToken>())
            .Returns(createdJob);

        var submitHandler = new SubmitReviewJobHandler(intakeStore, queue, NullLogger<SubmitReviewJobHandler>.Instance);
        var sut = new WebhookReviewActivationService(
            iterationResolver,
            submitHandler,
            NullLogger<WebhookReviewActivationService>.Instance);

        var actionSummaries = await sut.ActivateAsync(
            configuration,
            delivery,
            new WebhookEventClassification(WebhookEventKind.ReviewerAssigned),
            CancellationToken.None);

        Assert.Contains(
            actionSummaries,
            summary => summary.Contains("reviewer assignment", StringComparison.OrdinalIgnoreCase));
        await queue.Received(1).EnqueueAsync(createdJob.Id, Arg.Any<CancellationToken>());
    }

    private static WebhookConfigurationDto CreateConfiguration()
    {
        return new WebhookConfigurationDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            WebhookProviderType.AzureDevOps,
            "path-key",
            "https://dev.azure.com/org",
            "project",
            true,
            DateTimeOffset.UtcNow,
            [
                WebhookEventType.PullRequestCreated, WebhookEventType.PullRequestUpdated,
                WebhookEventType.PullRequestCommented,
            ],
            [],
            SecretCiphertext: "ciphertext",
            ReviewTemperature: 0.25f);
    }

    private static IncomingWebhookDelivery CreateDelivery(IReadOnlyList<Guid>? reviewerIds = null)
    {
        return new IncomingWebhookDelivery(
            "path-key",
            "git.pullrequest.updated",
            WebhookEventType.PullRequestUpdated,
            "repo-1",
            42,
            "refs/heads/feature/test",
            "refs/heads/main",
            "active",
            reviewerIds ?? []);
    }
}
