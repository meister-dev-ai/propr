// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Commands.HandleProviderWebhookDelivery;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Dtos;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;

namespace MeisterDev.ProPR.Application.Tests.Features.Crawling.Webhooks;

public sealed class HandleProviderWebhookDeliveryHandlerTests
{
    // The defect this exists for: intake used to read the pull request from the provider inside the
    // provider's own request, and every provider gives up after a few seconds. A burst then dropped
    // exactly the deliveries that arrived together. Accepting first is what breaks that tie.
    [Fact]
    public async Task HandleAsync_ByDefault_AcceptsTheDeliveryAndQueuesItWithoutTouchingTheProvider()
    {
        var configuration = CreateConfiguration([WebhookEventType.PullRequestCommented]);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, configuration.OrganizationUrl);
        var repository = new RepositoryRef(host, "repo-1", "project", "project");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var reviewer = new ReviewerIdentity(host, "reviewer-guid", "meister-bot", "Meister Bot", true);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var reviewDiscoveryProvider = Substitute.For<IReviewDiscoveryProvider>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        var queue = Substitute.For<IWebhookDeliveryQueue>();
        queue.EnqueueAsync(Arg.Any<WebhookDeliveryQueueSubmission>(), Arg.Any<CancellationToken>()).Returns(true);

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.AzureDevOps).Returns(ingressService);
        providerRegistry.GetCodeReviewQueryService(ScmProvider.AzureDevOps).Returns(queryService);
        providerRegistry.GetReviewDiscoveryProvider(ScmProvider.AzureDevOps).Returns(reviewDiscoveryProvider);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        clientRegistry.GetReviewerIdentityAsync(configuration.ClientId, host, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(reviewer));
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-1",
                    "pull_request.commented",
                    "ms.vss-code.git-pullrequest-comment-event",
                    repository,
                    review,
                    null,
                    "refs/heads/feature/test",
                    "refs/heads/main",
                    null));
        queryService.GetReviewAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(
                new ReviewDiscoveryItemDto(
                    ScmProvider.AzureDevOps,
                    repository,
                    review,
                    CodeReviewState.Open,
                    null,
                    reviewer,
                    "PR 42",
                    null,
                    "feature/test",
                    "main"));
        reviewDiscoveryProvider.ListOpenReviewsAsync(
                configuration.ClientId,
                repository,
                reviewer,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ReviewDiscoveryItemDto(
                    ScmProvider.AzureDevOps,
                    repository,
                    review,
                    CodeReviewState.Open,
                    null,
                    reviewer,
                    "PR 42",
                    null,
                    "feature/test",
                    "main"),
            ]);
        queryService.GetLatestRevisionAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(new ReviewRevision("head-sha", "base-sha", null, "7", "base-sha...head-sha"));
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Processed shared Azure DevOps comment delivery."]));
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            queue);
        var payload = "{\"eventType\":\"ms.vss-code.git-pullrequest-comment-event\"}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Basic valid",
        };

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.AzureDevOps, "path-key", headers, payload,
                WebhookDeliveryProcessingMode.AcceptAndQueue),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);
        Assert.Equal(200, result.HttpStatusCode);

        await queue.Received(1).EnqueueAsync(
            Arg.Is<WebhookDeliveryQueueSubmission>(submission =>
                submission.WebhookConfigurationId == configuration.Id
                && submission.Provider == ScmProvider.AzureDevOps
                && submission.PathKey == "path-key"
                && submission.Payload == payload),
            Arg.Any<CancellationToken>());

        // Nothing reached the provider on the caller's thread, which the queueing mode is for.
        await synchronizationService.DidNotReceiveWithAnyArgs()
            .SynchronizeAsync(default!, default);
    }

    // Providers retry a delivery they consider failed. The retry carries the same delivery id, and the answer
    // has to stay an acceptance, because refusing it makes the provider retry more often, while the review
    // happens once.
    [Fact]
    public async Task HandleAsync_WhenTheProviderRetriesADelivery_AcceptsItWithoutQueueingItTwice()
    {
        var configuration = CreateConfiguration([WebhookEventType.PullRequestCommented]);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, configuration.OrganizationUrl);
        var repository = new RepositoryRef(host, "repo-1", "project", "project");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var reviewer = new ReviewerIdentity(host, "reviewer-guid", "meister-bot", "Meister Bot", true);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var reviewDiscoveryProvider = Substitute.For<IReviewDiscoveryProvider>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        var queue = Substitute.For<IWebhookDeliveryQueue>();
        var discussions = Substitute.For<IDiscussionSynchronizationService>();
        var discussionTarget = new PullRequestThreadSnapshotTarget(
            configuration.ClientId, Guid.NewGuid(), host.Provider,
            configuration.OrganizationUrl, configuration.ProjectId, "repo-1", 42);
        discussions.ResolveTargetAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>()).Returns(discussionTarget);

        // Already queued: this is the provider's retry of a delivery it was already told was accepted.
        queue.EnqueueAsync(Arg.Any<WebhookDeliveryQueueSubmission>(), Arg.Any<CancellationToken>()).Returns(false);

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.AzureDevOps).Returns(ingressService);
        providerRegistry.GetCodeReviewQueryService(ScmProvider.AzureDevOps).Returns(queryService);
        providerRegistry.GetReviewDiscoveryProvider(ScmProvider.AzureDevOps).Returns(reviewDiscoveryProvider);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        clientRegistry.GetReviewerIdentityAsync(configuration.ClientId, host, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(reviewer));
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-1",
                    "pull_request.commented",
                    "ms.vss-code.git-pullrequest-comment-event",
                    repository,
                    review,
                    null,
                    "refs/heads/feature/test",
                    "refs/heads/main",
                    null));
        queryService.GetReviewAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(
                new ReviewDiscoveryItemDto(
                    ScmProvider.AzureDevOps,
                    repository,
                    review,
                    CodeReviewState.Open,
                    null,
                    reviewer,
                    "PR 42",
                    null,
                    "feature/test",
                    "main"));
        reviewDiscoveryProvider.ListOpenReviewsAsync(
                configuration.ClientId,
                repository,
                reviewer,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ReviewDiscoveryItemDto(
                    ScmProvider.AzureDevOps,
                    repository,
                    review,
                    CodeReviewState.Open,
                    null,
                    reviewer,
                    "PR 42",
                    null,
                    "feature/test",
                    "main"),
            ]);
        queryService.GetLatestRevisionAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(new ReviewRevision("head-sha", "base-sha", null, "7", "base-sha...head-sha"));
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Processed shared Azure DevOps comment delivery."]));
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            queue, discussions: discussions);
        var payload = "{\"eventType\":\"ms.vss-code.git-pullrequest-comment-event\"}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Basic valid",
        };

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.AzureDevOps, "path-key", headers, payload,
                WebhookDeliveryProcessingMode.AcceptAndQueue),
            CancellationToken.None);

        await discussions.DidNotReceive().RequestAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);
        Assert.Equal(200, result.HttpStatusCode);
        Assert.Contains(result.ActionSummaries, summary => summary.Contains("already queued", StringComparison.Ordinal));
        await queue.Received(1).EnqueueAsync(
            Arg.Is<WebhookDeliveryQueueSubmission>(submission => submission.DiscussionTarget == discussionTarget), Arg.Any<CancellationToken>());
        await sut.HandleAsync(
            new(
                ScmProvider.AzureDevOps, "path-key", headers, payload, WebhookDeliveryProcessingMode.Process,
                Guid.NewGuid(), DiscussionRefreshRequested: true));
        await discussions.DidNotReceive().RequestAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await discussions.DidNotReceive().RequestFromDeliveryAsync(
            Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<string?>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await synchronizationService.Received(1).SynchronizeAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_AzureDevOpsCommentDelivery_UsesWebhookSecretAndSharedSynchronization()
    {
        var configuration = CreateConfiguration([WebhookEventType.PullRequestCommented]);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, configuration.OrganizationUrl);
        var repository = new RepositoryRef(host, "repo-1", "project", "project");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var reviewer = new ReviewerIdentity(host, "reviewer-guid", "meister-bot", "Meister Bot", true);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var reviewDiscoveryProvider = Substitute.For<IReviewDiscoveryProvider>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.AzureDevOps).Returns(ingressService);
        providerRegistry.GetCodeReviewQueryService(ScmProvider.AzureDevOps).Returns(queryService);
        providerRegistry.GetReviewDiscoveryProvider(ScmProvider.AzureDevOps).Returns(reviewDiscoveryProvider);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        clientRegistry.GetReviewerIdentityAsync(configuration.ClientId, host, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(reviewer));
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-1",
                    "pull_request.commented",
                    "ms.vss-code.git-pullrequest-comment-event",
                    repository,
                    review,
                    null,
                    "refs/heads/feature/test",
                    "refs/heads/main",
                    null));
        queryService.GetReviewAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(
                new ReviewDiscoveryItemDto(
                    ScmProvider.AzureDevOps,
                    repository,
                    review,
                    CodeReviewState.Open,
                    null,
                    reviewer,
                    "PR 42",
                    null,
                    "feature/test",
                    "main"));
        reviewDiscoveryProvider.ListOpenReviewsAsync(
                configuration.ClientId,
                repository,
                reviewer,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ReviewDiscoveryItemDto(
                    ScmProvider.AzureDevOps,
                    repository,
                    review,
                    CodeReviewState.Open,
                    null,
                    reviewer,
                    "PR 42",
                    null,
                    "feature/test",
                    "main"),
            ]);
        queryService.GetLatestRevisionAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(new ReviewRevision("head-sha", "base-sha", null, "7", "base-sha...head-sha"));
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Processed shared Azure DevOps comment delivery."]));
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());
        var payload = "{\"eventType\":\"ms.vss-code.git-pullrequest-comment-event\"}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Basic valid",
        };

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.AzureDevOps, "path-key", headers, payload,
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);
        Assert.Equal(200, result.HttpStatusCode);
        Assert.Equal("accepted", result.ResponseStatus);
        Assert.Contains("Processed shared Azure DevOps comment delivery.", result.ActionSummaries);

        await ingressService.Received(1)
            .VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                payload,
                "webhook-secret",
                Arg.Any<CancellationToken>());
        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.Provider == ScmProvider.AzureDevOps &&
                    request.Host == host &&
                    request.Repository == repository &&
                    request.CodeReview == review &&
                    request.RequestedReviewerIdentity == reviewer &&
                    request.SummaryLabel == "pull request commented" &&
                    request.PullRequestStatus == PrStatus.Active &&
                    request.AllowReviewSubmission),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_DisabledProvider_ReturnsNotFoundWithoutResolvingConfiguration()
    {
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        var providerActivationService = Substitute.For<IProviderActivationService>();

        providerActivationService.IsEnabledAsync(ScmProvider.GitHub, Arg.Any<CancellationToken>())
            .Returns(false);

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>(),
            providerActivationService);

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.GitHub, "path-key", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Rejected, result.DeliveryOutcome);
        Assert.Equal(404, result.HttpStatusCode);

        await configurationRepository.DidNotReceive()
            .GetActiveByPathKeyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        providerRegistry.DidNotReceiveWithAnyArgs().GetWebhookIngressService(default);
        await synchronizationService.DidNotReceiveWithAnyArgs().SynchronizeAsync(default!);
    }

    [Theory]
    [InlineData(ScmProvider.AzureDevOps, WebhookProviderType.AzureDevOps, "https://dev.azure.com/org")]
    [InlineData(ScmProvider.GitHub, WebhookProviderType.GitHub, "https://github.com/org")]
    public async Task HandleAsync_RecordedAzureCanonicalReferenceRepairsSparsePayloadAcrossCurrentFamilies(
        ScmProvider provider, WebhookProviderType providerType, string sourceScope)
    {
        var configuration = new WebhookConfigurationDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            providerType,
            "path-key",
            sourceScope,
            "project-guid",
            true,
            DateTimeOffset.UtcNow,
            [WebhookEventType.PullRequestCommented],
            [
                new WebhookRepoFilterDto(
                    Guid.NewGuid(),
                    "meister-propr",
                    ["main"],
                    new CanonicalSourceReferenceDto("azureDevOps", "repo-guid"),
                    "Meister ProPR"),
            ],
            SecretCiphertext: "ciphertext");
        var host = new ProviderHostRef(provider, configuration.OrganizationUrl);
        var sparseRepository = new RepositoryRef(host, "meister-propr", "meister-propr", "meister-propr");
        var sparseReview = new CodeReviewRef(sparseRepository, CodeReviewPlatformKind.PullRequest, "26", 26);
        var canonicalRepository = new RepositoryRef(host, "repo-guid", "project-guid", "project-guid");
        var canonicalReview = new CodeReviewRef(canonicalRepository, CodeReviewPlatformKind.PullRequest, "26", 26);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(provider).Returns(ingressService);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-1",
                    "pull_request.commented",
                    "ms.vss-code.git-pullrequest-comment-event",
                    sparseRepository,
                    sparseReview,
                    null,
                    "refs/heads/feature/test",
                    "refs/heads/main",
                    null));
        providerRegistry.GetCodeReviewQueryService(provider).Returns(queryService);
        queryService.GetLatestRevisionAsync(configuration.ClientId, canonicalReview, Arg.Any<CancellationToken>())
            .Returns(new ReviewRevision("head-sha", "base-sha", null, "26", "base-sha...head-sha"));
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Submitted review intake job."]));
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                provider, "path-key", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);

        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.ProviderProjectKey == "project-guid"
                    && request.RepositoryId == "repo-guid"
                    && request.Repository != null
                    && request.Repository.ExternalRepositoryId == "repo-guid"
                    && request.Repository.OwnerOrNamespace == "project-guid"
                    && request.Repository.ProjectPath == "project-guid"
                    && request.CodeReview != null
                    && request.CodeReview.Repository.ExternalRepositoryId == "repo-guid"
                    && request.CodeReview.Repository.ProjectPath == "project-guid"),
                Arg.Any<CancellationToken>());
        await queryService.Received(1)
            .GetLatestRevisionAsync(configuration.ClientId, canonicalReview, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_UnknownPathKey_ReturnsGenericNotFoundWithoutPersistingLog()
    {
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("missing-path", Arg.Any<CancellationToken>())
            .Returns((WebhookConfigurationDto?)null);

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.GitHub, "missing-path", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Rejected, result.DeliveryOutcome);
        Assert.Equal(404, result.HttpStatusCode);
        Assert.Null(result.FailureReason);

        await deliveryLogRepository.DidNotReceiveWithAnyArgs()
            .AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default);
        providerRegistry.DidNotReceiveWithAnyArgs().GetWebhookIngressService(default);
        await synchronizationService.DidNotReceiveWithAnyArgs().SynchronizeAsync(default!);
    }

    [Fact]
    public async Task HandleAsync_PathKeyForDifferentProvider_ReturnsGenericNotFoundAndPersistsGenericRejection()
    {
        var configuration = CreateConfiguration([WebhookEventType.PullRequestCommented]);
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Rejected, 404)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.GitHub, "path-key", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Rejected, result.DeliveryOutcome);
        Assert.Equal(404, result.HttpStatusCode);
        Assert.Null(result.FailureReason);

        await deliveryLogRepository.Received(1)
            .AddAsync(
                configuration.Id,
                Arg.Any<DateTimeOffset>(),
                "unknown",
                WebhookDeliveryOutcome.Rejected,
                404,
                null,
                null,
                null,
                null,
                Arg.Is<IReadOnlyList<string>>(summaries => summaries.Count == 0),
                null,
                Arg.Any<CancellationToken>());
        providerRegistry.DidNotReceiveWithAnyArgs().GetWebhookIngressService(default);
        await synchronizationService.DidNotReceiveWithAnyArgs().SynchronizeAsync(default!);
    }

    /// <summary>
    ///     A provider is entitled to send events this product does not act on, and answering those with a
    ///     client error is counted against the hook until the provider disables it, taking the deliveries
    ///     that do matter with it. A payload that is genuinely broken still earns its 400.
    /// </summary>
    [Fact]
    public async Task HandleAsync_AnEventProPrDoesNotActOn_IsAcknowledgedRatherThanRejected()
    {
        var configuration = CreateConfiguration([WebhookEventType.PullRequestCommented]);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.AzureDevOps).Returns(ingressService);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        ingressService.VerifyAsync(
                Arg.Any<Guid>(),
                Arg.Any<ProviderHostRef>(),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                Arg.Any<Guid>(),
                Arg.Any<ProviderHostRef>(),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new UnsupportedWebhookEventException("GitLab sent Note Hook."));
        deliveryLogRepository.AddAsync(default, default, default!, default, default, default, default, default, default, default!, default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Ignored, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            Substitute.For<IClientRegistry>(),
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.AzureDevOps,
                "path-key",
                CreateHeaders(),
                "{\"object_kind\":\"note\"}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Ignored, result.DeliveryOutcome);
        Assert.Equal(200, result.HttpStatusCode);
        await synchronizationService.DidNotReceiveWithAnyArgs().SynchronizeAsync(default!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_InvalidWebhookSignature_ReturnsUnauthorizedWithoutParsingPayload(bool useDeclaredDiagnostic)
    {
        var configuration = CreateConfiguration([WebhookEventType.PullRequestCommented]);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, configuration.OrganizationUrl);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var metadata = Substitute.For<IWebhookIngressPolicy>();
        if (useDeclaredDiagnostic)
        {
            metadata.ReadEventType(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns("native-diagnostic");
            providerRegistry.GetWebhookIngressPolicy(ScmProvider.AzureDevOps).Returns(metadata);
        }

        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.AzureDevOps).Returns(ingressService);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(false);
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Rejected, 401)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var payload = "{\"eventType\":\"ms.vss-code.git-pullrequest-comment-event\"}";
        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.AzureDevOps, "path-key", CreateHeaders(), payload,
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Rejected, result.DeliveryOutcome);
        Assert.Equal(401, result.HttpStatusCode);
        Assert.Equal("Webhook signature or authorization header was missing or invalid.", result.FailureReason);

        await ingressService.DidNotReceiveWithAnyArgs().ParseAsync(default, default!, default!, default!);
        await synchronizationService.DidNotReceiveWithAnyArgs().SynchronizeAsync(default!);
        await deliveryLogRepository.Received(1)
            .AddAsync(
                configuration.Id,
                Arg.Any<DateTimeOffset>(),
                useDeclaredDiagnostic ? "native-diagnostic" : "unknown",
                WebhookDeliveryOutcome.Rejected,
                401,
                null,
                null,
                null,
                null,
                Arg.Is<IReadOnlyList<string>>(summaries => summaries.Count == 0),
                "Webhook signature or authorization header was missing or invalid.",
                Arg.Any<CancellationToken>());
        metadata.DidNotReceiveWithAnyArgs().ReadDeliveryKey(default!);
    }

    [Fact]
    public async Task
        HandleAsync_ForgejoDelivery_WithSyntheticRevision_RefreshesLatestProviderRevisionBeforeSynchronization()
    {
        var configuration = new WebhookConfigurationDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            WebhookProviderType.Forgejo,
            "path-key",
            "https://codeberg.example.com",
            "local_admin",
            true,
            DateTimeOffset.UtcNow,
            [WebhookEventType.PullRequestUpdated],
            [new WebhookRepoFilterDto(Guid.NewGuid(), "local_admin/propr", ["main"], null, "propr")],
            SecretCiphertext: "ciphertext");
        var host = new ProviderHostRef(ScmProvider.Forgejo, configuration.OrganizationUrl);
        var repository = new RepositoryRef(host, "local_admin/propr", "local_admin", "local_admin/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "100001", 1);
        var invalidRevision = new ReviewRevision(
            "review_requested-head-sha",
            "base-sha",
            "base-sha",
            "review_requested-head-sha",
            "base-sha...review_requested-head-sha");
        var refreshedRevision = new ReviewRevision(
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233",
            "00112233445566778899aabbccddeeff00112233",
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233...aabbccddeeff00112233445566778899aabbccdd");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var reviewDiscoveryProvider = Substitute.For<IReviewDiscoveryProvider>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.Forgejo).Returns(ingressService);
        providerRegistry.GetCodeReviewQueryService(ScmProvider.Forgejo).Returns(queryService);
        providerRegistry.GetReviewDiscoveryProvider(ScmProvider.Forgejo).Returns(reviewDiscoveryProvider);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        clientRegistry.GetReviewerIdentityAsync(configuration.ClientId, host, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(reviewer));
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-1",
                    "reviewer_assignment",
                    "pull_request",
                    repository,
                    review,
                    invalidRevision,
                    "feature/test-branch",
                    "main",
                    null));
        queryService.GetReviewAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(
                new ReviewDiscoveryItemDto(
                    ScmProvider.Forgejo,
                    repository,
                    review,
                    CodeReviewState.Open,
                    refreshedRevision,
                    reviewer,
                    "PR 1",
                    null,
                    "feature/test-branch",
                    "main"));
        reviewDiscoveryProvider.ListOpenReviewsAsync(
                configuration.ClientId,
                repository,
                reviewer,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ReviewDiscoveryItemDto(
                    ScmProvider.Forgejo,
                    repository,
                    review,
                    CodeReviewState.Open,
                    refreshedRevision,
                    reviewer,
                    "PR 1",
                    null,
                    "feature/test-branch",
                    "main"),
            ]);
        queryService.GetLatestRevisionAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(refreshedRevision);
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Submitted review intake job."]));
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.Forgejo, "path-key", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);

        await queryService.Received(1)
            .GetLatestRevisionAsync(configuration.ClientId, review, Arg.Any<CancellationToken>());
        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.Provider == ScmProvider.Forgejo
                    && request.CodeReview == review
                    && request.ReviewRevision == refreshedRevision),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_GitHubConfiguredReviewerNotAssigned_SkipsReviewSynchronization()
    {
        var configuration = new WebhookConfigurationDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            WebhookProviderType.GitHub,
            "path-key",
            "https://github.com",
            "acme",
            true,
            DateTimeOffset.UtcNow,
            [WebhookEventType.PullRequestUpdated],
            [new WebhookRepoFilterDto(Guid.NewGuid(), "acme/propr", ["main"], null, "acme/propr")],
            SecretCiphertext: "ciphertext");
        var host = new ProviderHostRef(ScmProvider.GitHub, configuration.OrganizationUrl);
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var configuredReviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var otherReviewer = new ReviewerIdentity(host, "123", "someone-else", "Someone Else", false);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var reviewDiscoveryProvider = Substitute.For<IReviewDiscoveryProvider>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.GitHub).Returns(ingressService);
        providerRegistry.GetCodeReviewQueryService(ScmProvider.GitHub).Returns(queryService);
        providerRegistry.GetReviewDiscoveryProvider(ScmProvider.GitHub).Returns(reviewDiscoveryProvider);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        clientRegistry.GetReviewerIdentityAsync(configuration.ClientId, host, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(configuredReviewer));
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-1",
                    "pull_request.updated",
                    "pull_request",
                    repository,
                    review,
                    new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"),
                    "feature/test",
                    "main",
                    null));
        queryService.GetReviewAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(
                new ReviewDiscoveryItemDto(
                    ScmProvider.GitHub,
                    repository,
                    review,
                    CodeReviewState.Open,
                    new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"),
                    otherReviewer,
                    "Different pull request",
                    "https://github.com/acme/propr/pull/42",
                    "feature/test",
                    "main"));
        reviewDiscoveryProvider.ListOpenReviewsAsync(
                configuration.ClientId,
                repository,
                configuredReviewer,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ReviewDiscoveryItemDto(
                    ScmProvider.GitHub,
                    repository,
                    new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4300", 43),
                    CodeReviewState.Open,
                    new ReviewRevision("other-head", "other-base", null, "other-head", "other-base...other-head"),
                    otherReviewer,
                    "Different pull request",
                    "https://github.com/acme/propr/pull/43",
                    "feature/other",
                    "main"),
            ]);
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.GitHub, "path-key", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);
        Assert.Equal(200, result.HttpStatusCode);
        Assert.Contains(
            result.ActionSummaries,
            summary => summary.Contains("not currently assigned", StringComparison.OrdinalIgnoreCase));

        await reviewDiscoveryProvider.Received(1)
            .ListOpenReviewsAsync(configuration.ClientId, repository, configuredReviewer, Arg.Any<CancellationToken>());
        await synchronizationService.DidNotReceiveWithAnyArgs().SynchronizeAsync(default!);
    }

    [Fact]
    public async Task HandleAsync_ForgejoConfiguredReviewerMatchedByExactReviewQuery_SynchronizesReview()
    {
        var configuration = new WebhookConfigurationDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            WebhookProviderType.Forgejo,
            "path-key",
            "https://codeberg.example.com",
            "local_admin",
            true,
            DateTimeOffset.UtcNow,
            [WebhookEventType.PullRequestUpdated],
            [new WebhookRepoFilterDto(Guid.NewGuid(), "local_admin/propr", ["main"], null, "propr")],
            SecretCiphertext: "ciphertext");
        var host = new ProviderHostRef(ScmProvider.Forgejo, configuration.OrganizationUrl);
        var repository = new RepositoryRef(host, "local_admin/propr", "local_admin", "local_admin/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "9009", 9);
        var revision = new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "17", "local_admin", "Local Admin", false);
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var reviewDiscoveryProvider = Substitute.For<IReviewDiscoveryProvider>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.Forgejo).Returns(ingressService);
        providerRegistry.GetCodeReviewQueryService(ScmProvider.Forgejo).Returns(queryService);
        providerRegistry.GetReviewDiscoveryProvider(ScmProvider.Forgejo).Returns(reviewDiscoveryProvider);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        clientRegistry.GetReviewerIdentityAsync(configuration.ClientId, host, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(reviewer));
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-1",
                    "pull_request.updated",
                    "pull_request",
                    repository,
                    review,
                    revision,
                    "feature/test",
                    "main",
                    null));
        queryService.GetReviewAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(
                new ReviewDiscoveryItemDto(
                    ScmProvider.Forgejo,
                    repository,
                    review,
                    CodeReviewState.Open,
                    revision,
                    reviewer,
                    "Forgejo PR 9",
                    "https://codeberg.example.com/local_admin/propr/pulls/9",
                    "feature/test",
                    "main"));
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Submitted review intake job."]));
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.Forgejo, "path-key", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);
        Assert.Contains("Submitted review intake job.", result.ActionSummaries);

        await queryService.Received(1).GetReviewAsync(configuration.ClientId, review, Arg.Any<CancellationToken>());
        await reviewDiscoveryProvider.DidNotReceiveWithAnyArgs()
            .ListOpenReviewsAsync(default, default!, default);
        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.Provider == ScmProvider.Forgejo && request.CodeReview == review),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_ForgejoPullRequestCommentDelivery_RefreshesLatestRevisionAndSynchronizesReview()
    {
        var configuration = new WebhookConfigurationDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            WebhookProviderType.Forgejo,
            "path-key",
            "https://codeberg.example.com",
            "local_admin",
            true,
            DateTimeOffset.UtcNow,
            [WebhookEventType.PullRequestCommented],
            [new WebhookRepoFilterDto(Guid.NewGuid(), "local_admin/propr", ["main"], null, "propr")],
            SecretCiphertext: "ciphertext");
        var host = new ProviderHostRef(ScmProvider.Forgejo, configuration.OrganizationUrl);
        var repository = new RepositoryRef(host, "local_admin/propr", "local_admin", "local_admin/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "9009", 9);
        var refreshedRevision = new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha");
        var ingressService = Substitute.For<IWebhookIngressService>();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var reviewDiscoveryProvider = Substitute.For<IReviewDiscoveryProvider>();
        var configurationRepository = Substitute.For<IWebhookConfigurationRepository>();
        var deliveryLogRepository = Substitute.For<IWebhookDeliveryLogRepository>();
        var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var clientRegistry = Substitute.For<IClientRegistry>();
        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();

        configurationRepository.GetActiveByPathKeyAsync("path-key", Arg.Any<CancellationToken>())
            .Returns(configuration);
        providerRegistry.GetWebhookIngressService(ScmProvider.Forgejo).Returns(ingressService);
        providerRegistry.GetCodeReviewQueryService(ScmProvider.Forgejo).Returns(queryService);
        providerRegistry.GetReviewDiscoveryProvider(ScmProvider.Forgejo).Returns(reviewDiscoveryProvider);
        secretProtectionCodec.Unprotect(configuration.SecretCiphertext!, "WebhookSecret").Returns("webhook-secret");
        ingressService.VerifyAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                "webhook-secret",
                Arg.Any<CancellationToken>())
            .Returns(true);
        ingressService.ParseAsync(
                configuration.ClientId,
                host,
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new WebhookDeliveryEnvelope(
                    host,
                    "delivery-9",
                    "pull_request.commented",
                    "pull_request_comment",
                    repository,
                    review,
                    null,
                    "feature/test",
                    "main",
                    null));
        queryService.GetLatestRevisionAsync(configuration.ClientId, review, Arg.Any<CancellationToken>())
            .Returns(refreshedRevision);
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Submitted review intake job."]));
        deliveryLogRepository.AddAsync(
                default,
                default,
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                default!,
                default)
            .ReturnsForAnyArgs(_ => Task.FromResult(CreateLogEntry(WebhookDeliveryOutcome.Accepted, 200)));

        var sut = new HandleProviderWebhookDeliveryHandler(
            configurationRepository,
            deliveryLogRepository,
            providerRegistry,
            clientRegistry,
            secretProtectionCodec,
            NullLogger<HandleProviderWebhookDeliveryHandler>.Instance,
            synchronizationService,
            Substitute.For<IWebhookDeliveryQueue>());

        var result = await sut.HandleAsync(
            new HandleProviderWebhookDeliveryCommand(
                ScmProvider.Forgejo, "path-key", CreateHeaders(), "{}",
                WebhookDeliveryProcessingMode.Process),
            CancellationToken.None);

        Assert.Equal(WebhookDeliveryOutcome.Accepted, result.DeliveryOutcome);
        await queryService.Received(1).GetLatestRevisionAsync(configuration.ClientId, review, Arg.Any<CancellationToken>());
        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.Provider == ScmProvider.Forgejo
                    && request.SummaryLabel == "pull request commented"
                    && request.ReviewRevision == refreshedRevision),
                Arg.Any<CancellationToken>());
    }

    private static Dictionary<string, string> CreateHeaders()
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Basic valid",
        };
    }

    private static WebhookConfigurationDto CreateConfiguration(IReadOnlyList<WebhookEventType> enabledEvents)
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
            enabledEvents,
            [
                new WebhookRepoFilterDto(
                    Guid.NewGuid(),
                    "repo-1",
                    ["main"],
                    new CanonicalSourceReferenceDto("azureDevOps", "repo-1"),
                    "repo-1"),
            ],
            SecretCiphertext: "ciphertext");
    }

    private static WebhookDeliveryLogEntryDto CreateLogEntry(WebhookDeliveryOutcome outcome, int statusCode)
    {
        return new WebhookDeliveryLogEntryDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            "ms.vss-code.git-pullrequest-comment-event",
            outcome,
            statusCode,
            "repo-1",
            42,
            "refs/heads/feature/test",
            "refs/heads/main",
            [],
            null);
    }
}
