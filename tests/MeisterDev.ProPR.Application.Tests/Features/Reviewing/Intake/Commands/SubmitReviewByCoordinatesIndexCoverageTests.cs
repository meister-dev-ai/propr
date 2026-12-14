// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Dtos;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewByCoordinates;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Intake.Commands;

/// <summary>
///     A review requested by coordinates for a repository that no crawl or webhook configuration covers, but that the
///     pull request index found in an enabled scope of the client.
/// </summary>
public sealed class SubmitReviewByCoordinatesIndexCoverageTests
{
    private static readonly Guid ClientId = Guid.Parse("2b0d5c0e-5f6a-4a2b-9a1f-7d4a2c9e1b33");
    private static readonly Guid ConnectionId = Guid.Parse("7c1e0d55-0a1b-4c2d-8e3f-4a5b6c7d8e9f");
    private static readonly Guid JobId = Guid.Parse("aa11bb22-cc33-dd44-ee55-ff6677889900");
    private static readonly Guid ScopeId = Guid.Parse("5c0e2b0d-6a5f-4b2a-8f1a-1b9e2c4a7d33");
    private static readonly Guid OtherScopeId = Guid.Parse("6d1f3c1e-7b6a-4c3b-9a2b-2c0f3d5b8e44");
    private static readonly Guid SecondConnectionId = Guid.Parse("8d2f1e66-1b2c-4d3e-9f4a-5b6c7d8e9f0a");
    private static readonly Guid SecondScopeId = Guid.Parse("7e2a4d2f-8c7b-4d4c-8b3c-3d1a4e6c9f55");

    [Fact]
    public async Task HandleAsync_IndexedRepositoryWithoutConfigurationQueuesReviewWithClientDefaults()
    {
        var fixture = new Fixture();

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
        Assert.Equal(JobId, result.JobId);
        var authorized = Assert.Single(fixture.Authorized);
        Assert.Equal(ScmProvider.GitHub, authorized.Provider);
        Assert.Equal("https://github.example.com", authorized.ProviderScopePath);
        Assert.Equal("acme", authorized.ProviderProjectKey);
        Assert.Equal(PullRequestActivationSource.Manual, authorized.ActivationSource);
        Assert.Equal(ProCursorSourceScopeMode.AllClientSources, authorized.ProCursorSourceScopeMode);
        Assert.Empty(authorized.ProCursorSourceIds);
        Assert.Null(authorized.ReviewTemperature);
        await fixture.Query.Received(1).GetReviewAsync(
            ClientId,
            Arg.Is<CodeReviewRef>(review => review.Repository.ExternalRepositoryId == "12345" && review.Repository.ProjectPath == "acme/propr"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_RepositoryNeitherConfiguredNorIndexedIsRefusedBeforeTheProviderIsAsked()
    {
        var fixture = new Fixture();
        fixture.Index.FindSourcesAsync(ClientId, "12345", Arg.Any<CancellationToken>()).Returns([]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
        await fixture.Query.DidNotReceiveWithAnyArgs().GetReviewAsync(default, default!);
        Assert.Empty(fixture.Authorized);
    }

    [Theory]
    [InlineData("https://other.example.com", "acme")]
    [InlineData("https://github.example.com", "other")]
    public async Task HandleAsync_IndexedSourceWithOtherScopeOrProjectDoesNotCover(string scopePath, string projectKey)
    {
        var fixture = new Fixture();
        fixture.Index.FindSourcesAsync(ClientId, "12345", Arg.Any<CancellationToken>())
            .Returns([Source() with { ProviderScopePath = scopePath, ProviderProjectKey = projectKey }]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
    }

    [Fact]
    public async Task HandleAsync_IndexedSourceOfAnInactiveConnectionDoesNotCover()
    {
        var fixture = new Fixture();
        fixture.Connections.GetByClientIdAsync(ClientId, Arg.Any<CancellationToken>()).Returns([Connection(isActive: false)]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
        Assert.Empty(fixture.Authorized);
    }

    // Two connections of the client list the repository, and the source records the first one, which an administrator
    // switched off. The enabled scope of the second, active connection still lists the repository, so the start goes
    // ahead.
    [Fact]
    public async Task HandleAsync_IndexedSourceOfAnInactiveConnectionListedByAScopeOfAnActiveConnectionCovers()
    {
        var fixture = new Fixture();
        fixture.Index.FindSourcesAsync(ClientId, "12345", Arg.Any<CancellationToken>()).Returns([Source() with { ScopeIds = [ScopeId, SecondScopeId] }]);
        fixture.Connections.GetByClientIdAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns([Connection(isActive: false), Connection(isActive: true) with { Id = SecondConnectionId }]);
        fixture.Scopes.GetByConnectionIdAsync(ClientId, SecondConnectionId, Arg.Any<CancellationToken>())
            .Returns([Scope(SecondScopeId, isEnabled: true) with { ConnectionId = SecondConnectionId }]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
        Assert.Single(fixture.Authorized);
        await fixture.Scopes.DidNotReceive().GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>());
    }

    // Disabling the scope that listed the repository ends the coverage at once, before the next enumeration of the
    // client replaces the index source.
    [Fact]
    public async Task HandleAsync_IndexedSourceWhoseScopeIsDisabledDoesNotCover()
    {
        var fixture = new Fixture();
        fixture.Scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>()).Returns([Scope(ScopeId, isEnabled: false)]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
        Assert.Empty(fixture.Authorized);
        await fixture.Query.DidNotReceiveWithAnyArgs().GetReviewAsync(default, default!);
    }

    [Fact]
    public async Task HandleAsync_IndexedSourceWhoseScopeWasDeletedDoesNotCover()
    {
        var fixture = new Fixture();
        fixture.Scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>()).Returns([]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
    }

    // A source recorded before the index kept the scopes of its repository cannot show that an enabled scope lists the
    // repository, so it covers nothing until the next enumeration records the scopes.
    [Fact]
    public async Task HandleAsync_IndexedSourceWithoutScopesDoesNotCover()
    {
        var fixture = new Fixture();
        fixture.Index.FindSourcesAsync(ClientId, "12345", Arg.Any<CancellationToken>()).Returns([Source() with { ScopeIds = [] }]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
    }

    [Fact]
    public async Task HandleAsync_IndexedSourceListedByAnEnabledAndADisabledScopeCovers()
    {
        var fixture = new Fixture();
        fixture.Index.FindSourcesAsync(ClientId, "12345", Arg.Any<CancellationToken>()).Returns([Source() with { ScopeIds = [OtherScopeId, ScopeId] }]);
        fixture.Scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>())
            .Returns([Scope(OtherScopeId, isEnabled: false), Scope(ScopeId, isEnabled: true)]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
    }

    [Fact]
    public async Task HandleAsync_IndexedSourceOfAScopeOfAnotherClientDoesNotCover()
    {
        var fixture = new Fixture();
        fixture.Scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>())
            .Returns([Scope(ScopeId, isEnabled: true) with { ClientId = Guid.NewGuid() }]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
    }

    [Fact]
    public async Task HandleAsync_CustomerRequestForAnIndexedRepositoryWithoutConfigurationIsRefused()
    {
        var fixture = new Fixture();

        var result = await fixture.Handler().HandleAsync(Command() with { IsCustomerRequest = true });

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
        Assert.Equal("No crawl or webhook configuration of this client covers the supplied coordinates.", result.Reason);
        Assert.Empty(fixture.Authorized);
        await fixture.Index.DidNotReceiveWithAnyArgs().FindSourcesAsync(default, default!, default);
        await fixture.Query.DidNotReceiveWithAnyArgs().GetReviewAsync(default, default!);
    }

    [Fact]
    public async Task HandleAsync_CustomerRequestCoveredByAConfigurationIsQueued()
    {
        var fixture = new Fixture();
        fixture.Crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([GitHubConfiguration()]);

        var result = await fixture.Handler().HandleAsync(Command() with { IsCustomerRequest = true });

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
        Assert.Single(fixture.Authorized);
        await fixture.Index.DidNotReceiveWithAnyArgs().FindSourcesAsync(default, default!, default);
    }

    [Fact]
    public async Task HandleAsync_ConfigurationCoveringTheRepositoryWinsOverTheIndex()
    {
        var fixture = new Fixture();
        fixture.Crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([GitHubConfiguration()]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
        Assert.Equal(0.2f, Assert.Single(fixture.Authorized).ReviewTemperature);
        await fixture.Index.DidNotReceiveWithAnyArgs().FindSourcesAsync(default, default!, default);
    }

    [Theory]
    [InlineData(PullRequestSynchronizationReviewDecision.Submitted)]
    [InlineData(PullRequestSynchronizationReviewDecision.DuplicateActiveJob)]
    public async Task HandleAsync_AcceptedReviewEndsThePauseOfAutomaticReviews(PullRequestSynchronizationReviewDecision decision)
    {
        var fixture = new Fixture { Decision = decision };

        await fixture.Handler().HandleAsync(Command());

        await fixture.Suppressions.Received(1).ClearPullRequestAsync(
            new PullRequestReviewSuppressionKey(ClientId, "https://github.example.com", "acme", "12345", 7),
            Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
    }

    // The Azure DevOps index source names the project by its name, and an earlier review job of the pull request
    // recorded the project by its identifier. A stop under the coordinates of that job paused the pull request there.
    // The accepted review ends the pause under the coordinates of the request and under those of every review job of the
    // pull request, which the jobs of the Azure DevOps host, the repository and the number give.
    [Fact]
    public async Task HandleAsync_AcceptedReviewEndsThePauseUnderTheCoordinatesOfEveryReviewJobOfThePullRequest()
    {
        const string azureHost = "https://dev.azure.com";
        const string scope = "https://dev.azure.com/org";
        const string repositoryId = "6f1c2d3e-0000-4000-8000-00000000abcd";
        const string projectId = "0d8a7b6c-0000-4000-8000-00000000ef01";
        var fixture = new Fixture();
        fixture.Index.FindSourcesAsync(ClientId, repositoryId, Arg.Any<CancellationToken>())
            .Returns(
            [
                Source() with
                {
                    Provider = ScmProvider.AzureDevOps, HostBaseUrl = azureHost, ProviderScopePath = scope, ProviderProjectKey = "Shop",
                    RepositoryId = repositoryId,
                },
            ]);
        fixture.Connections.GetByClientIdAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns([Connection(isActive: true) with { ProviderFamily = ScmProvider.AzureDevOps, HostBaseUrl = azureHost }]);
        var repository = new RepositoryRef(new ProviderHostRef(ScmProvider.AzureDevOps, azureHost), repositoryId, "Shop", "Shop/shop");
        fixture.Query.GetReviewAsync(Arg.Any<Guid>(), Arg.Any<CodeReviewRef>(), Arg.Any<CancellationToken>())
            .Returns(
                OpenPullRequest() with
                {
                    Provider = ScmProvider.AzureDevOps,
                    Repository = repository,
                    CodeReview = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "7", 7),
                });
        fixture.JobCoordinates.ReadJobCoordinatesAsync(ClientId, ScmProvider.AzureDevOps, azureHost, repositoryId, 7, Arg.Any<CancellationToken>())
            .Returns([new PrCoordinates(scope, "Shop", repositoryId), new PrCoordinates(scope, projectId, repositoryId)]);

        var result = await fixture.Handler().HandleAsync(new SubmitReviewByCoordinatesCommand(ClientId, scope, "Shop", repositoryId, 7));

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
        await fixture.Suppressions.Received(1).ClearPullRequestAsync(
            new PullRequestReviewSuppressionKey(ClientId, scope, "Shop", repositoryId, 7), Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        await fixture.Suppressions.Received(1).ClearPullRequestAsync(
            new PullRequestReviewSuppressionKey(ClientId, scope, projectId, repositoryId, 7), Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        await fixture.Suppressions.ReceivedWithAnyArgs(2).ClearPullRequestAsync(default!, default);
    }

    [Fact]
    public async Task HandleAsync_RefusedReviewKeepsThePauseOfAutomaticReviews()
    {
        var fixture = new Fixture { Decision = PullRequestSynchronizationReviewDecision.NoReviewChanges };

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotSubmittable, result.Outcome);
        await fixture.Suppressions.DidNotReceiveWithAnyArgs().ClearPullRequestAsync(default!, default);
    }

    [Fact]
    public async Task HandleAsync_FailureToEndThePauseStillReportsTheQueuedReview()
    {
        var fixture = new Fixture();
        fixture.Suppressions.ClearPullRequestAsync(Arg.Any<PullRequestReviewSuppressionKey>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("store unavailable"));

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
    }

    // The index holds the path acme/propr for repository 12345. After a rename and a new repository under the old
    // name, GitHub answers for the new repository, which has another identifier.
    [Fact]
    public async Task HandleAsync_ProviderAnswersForAnotherRepositoryAtTheIndexedPath_IsRefused()
    {
        var fixture = new Fixture();
        fixture.Query.GetReviewAsync(Arg.Any<Guid>(), Arg.Any<CodeReviewRef>(), Arg.Any<CancellationToken>())
            .Returns(OpenPullRequest() with { ProviderRepositoryId = "67890" });

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.NotAuthorized, result.Outcome);
        await fixture.Synchronization.DidNotReceiveWithAnyArgs().PrepareAsync(default!, default);
        await fixture.Suppressions.DidNotReceiveWithAnyArgs().ClearPullRequestAsync(default!, default);
    }

    [Fact]
    public async Task HandleAsync_ProviderReportsTheIndexedRepository_QueuesTheReview()
    {
        var fixture = new Fixture();
        fixture.Query.GetReviewAsync(Arg.Any<Guid>(), Arg.Any<CodeReviewRef>(), Arg.Any<CancellationToken>())
            .Returns(OpenPullRequest() with { ProviderRepositoryId = "12345" });

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(SubmitReviewByCoordinatesOutcome.Submitted, result.Outcome);
    }

    private static SubmitReviewByCoordinatesCommand Command() => new(ClientId, "https://github.example.com", "acme", "12345", 7);

    private static PullRequestIndexSource Source() => new(
        Guid.Parse("0f0e0d0c-0b0a-4909-8807-060504030201"),
        ClientId,
        ConnectionId,
        ScmProvider.GitHub,
        "https://github.example.com",
        "https://github.example.com",
        "acme",
        "12345",
        "acme",
        "acme/propr",
        "propr",
        "acme",
        "acme/propr",
        null,
        null,
        DateTimeOffset.UnixEpoch,
        null,
        ScopeIds: [ScopeId]);

    private static ClientScmScopeDto Scope(Guid id, bool isEnabled) => new(
        id,
        ClientId,
        ConnectionId,
        "organization",
        "acme",
        "acme",
        "Acme",
        "verified",
        isEnabled,
        null,
        null,
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch);

    private static ClientScmConnectionDto Connection(bool isActive) => new(
        ConnectionId,
        ClientId,
        ScmProvider.GitHub,
        "https://github.example.com",
        ScmAuthenticationKind.PersonalAccessToken,
        null,
        null,
        "GitHub",
        isActive,
        "verified",
        null,
        null,
        null,
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch);

    private static CrawlConfigurationDto GitHubConfiguration() => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        ClientId,
        ScmProvider.GitHub,
        "https://github.example.com",
        "acme",
        300,
        true,
        DateTimeOffset.UnixEpoch,
        [new CrawlRepoFilterDto(Guid.Parse("22222222-2222-2222-2222-222222222222"), "propr", [], null, "propr")],
        ReviewTemperature: 0.2f);

    private static ReviewDiscoveryItemDto OpenPullRequest()
    {
        var repository = new RepositoryRef(new ProviderHostRef(ScmProvider.GitHub, "https://github.example.com"), "12345", "acme", "acme/propr");
        return new ReviewDiscoveryItemDto(
            ScmProvider.GitHub,
            repository,
            new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "7", 7),
            CodeReviewState.Open,
            new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"),
            null,
            "Validate the cart total",
            "https://github.example.com/acme/propr/pull/7",
            "feature/cart",
            "main");
    }

    private sealed class Fixture
    {
        public Fixture()
        {
            this.Crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
            this.Crawl.GetManagementTargetsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
            this.Crawl.AcquireReviewTargetAdmissionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IAsyncDisposable>());
            this.Webhooks.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
            this.Index.FindSourcesAsync(ClientId, "12345", Arg.Any<CancellationToken>()).Returns([Source()]);
            this.Connections.GetByClientIdAsync(ClientId, Arg.Any<CancellationToken>()).Returns([Connection(isActive: true)]);
            this.Scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>()).Returns([Scope(ScopeId, isEnabled: true)]);
            this.Query.GetReviewAsync(Arg.Any<Guid>(), Arg.Any<CodeReviewRef>(), Arg.Any<CancellationToken>()).Returns(OpenPullRequest());
            this.JobCoordinates.ReadJobCoordinatesAsync(
                    Arg.Any<Guid>(), Arg.Any<ScmProvider>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns([]);
            this.Synchronization.PrepareAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>())
                .Returns(call => new PreparedPullRequestSynchronization(
                    call.Arg<PullRequestSynchronizationRequest>(),
                    (authorized, _) =>
                    {
                        this.Authorized.Add(authorized);
                        return Task.FromResult(
                            new PullRequestSynchronizationOutcome(
                                this.Decision, PullRequestSynchronizationLifecycleDecision.None, ["Summary of the pass."], JobId));
                    }));
        }

        public ICrawlConfigurationRepository Crawl { get; } = Substitute.For<ICrawlConfigurationRepository>();

        public IWebhookConfigurationRepository Webhooks { get; } = Substitute.For<IWebhookConfigurationRepository>();

        public IPullRequestIndexStore Index { get; } = Substitute.For<IPullRequestIndexStore>();

        public IClientScmConnectionRepository Connections { get; } = Substitute.For<IClientScmConnectionRepository>();

        public IPullRequestReviewSuppressionStore Suppressions { get; } = Substitute.For<IPullRequestReviewSuppressionStore>();

        public IReviewJobCoordinateReader JobCoordinates { get; } = Substitute.For<IReviewJobCoordinateReader>();

        public IClientScmScopeRepository Scopes { get; } = Substitute.For<IClientScmScopeRepository>();

        public ICodeReviewQueryService Query { get; } = Substitute.For<ICodeReviewQueryService>();

        public IPullRequestSynchronizationService Synchronization { get; } = Substitute.For<IPullRequestSynchronizationService>();

        public List<PullRequestSynchronizationRequest> Authorized { get; } = [];

        public PullRequestSynchronizationReviewDecision Decision { get; init; } = PullRequestSynchronizationReviewDecision.Submitted;

        public SubmitReviewByCoordinatesHandler Handler()
        {
            var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
            registry.IsRegistered(Arg.Any<ScmProvider>()).Returns(true);
            registry.GetCodeReviewQueryService(Arg.Any<ScmProvider>()).Returns(this.Query);
            return new SubmitReviewByCoordinatesHandler(
                this.Crawl,
                this.Webhooks,
                registry,
                this.Synchronization,
                NullLogger<SubmitReviewByCoordinatesHandler>.Instance,
                this.Index,
                this.Connections,
                this.Suppressions,
                this.Scopes,
                this.JobCoordinates);
        }
    }
}
