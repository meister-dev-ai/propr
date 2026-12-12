// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Azure.Core;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     Unit tests for <see cref="AdoAssignedPrFetcher" />.
///     A <see cref="GitHttpClient" /> substitute is injected via
///     <see cref="AdoAssignedPrFetcher.GitClientResolver" /> to avoid a real ADO connection.
/// </summary>
public sealed class AdoAssignedPrFetcherTests
{
    [Theory]
    [InlineData("iterations")]
    [InlineData("revision")]
    public async Task AssignedDiscovery_DeadlineDoesNotReturnPartialResultsAfterNonCooperativeEnrichment(string phase)
    {
        var clock = new FakeTimeProvider();
        var git = Substitute.For<GitHttpClient>(new Uri("https://dev.azure.com/testorg"), new VssCredentials());
        git.GetPullRequestsByProjectAsync(
                Arg.Any<string>(), Arg.Any<GitPullRequestSearchCriteria>(), Arg.Any<int?>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                clock.Advance(TimeSpan.FromSeconds(7));
                return new List<GitPullRequest> { MakePr(1, Guid.NewGuid()), MakePr(2, Guid.NewGuid()) };
            });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var iterations = new TaskCompletionSource<List<GitPullRequestIteration>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var revision = new TaskCompletionSource<GitPullRequestIteration>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sdkToken = default;
        git.GetPullRequestIterationsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), false, null, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (phase == "iterations" && call.ArgAt<int>(2) == 2)
                {
                    sdkToken = call.ArgAt<CancellationToken>(5);
                    started.TrySetResult();
                    return iterations.Task;
                }

                return Task.FromResult(new List<GitPullRequestIteration> { new() { Id = 1 } });
            });
        git.GetPullRequestIterationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (call.ArgAt<int>(2) == 1)
                {
                    return Task.FromResult(
                        new GitPullRequestIteration
                        {
                            SourceRefCommit = new GitCommitRef { CommitId = "head" },
                            CommonRefCommit = new GitCommitRef { CommitId = "base" },
                        });
                }

                sdkToken = call.ArgAt<CancellationToken>(5);
                started.TrySetResult();
                return revision.Task;
            });
        var operation = BuildSut(git, timeProvider: clock).ListAssignedOpenReviewsAsync(DefaultConfig);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            clock.Advance(TimeSpan.FromSeconds(8));
            Assert.True(sdkToken.IsCancellationRequested);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            iterations.TrySetResult([new() { Id = 1 }]);
            revision.TrySetResult(new());
            try
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public async Task AssignedDiscovery_CallerCancellationBoundsNonCooperativeIterationRead()
    {
        var git = Substitute.For<GitHttpClient>(new Uri("https://dev.azure.com/testorg"), new VssCredentials());
        git.GetPullRequestsByProjectAsync(
                Arg.Any<string>(), Arg.Any<GitPullRequestSearchCriteria>(), Arg.Any<int?>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new List<GitPullRequest> { MakePr(1, Guid.NewGuid()) });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<List<GitPullRequestIteration>>(TaskCreationOptions.RunContinuationsAsynchronously);
        git.GetPullRequestIterationsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), false, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return pending.Task;
            });
        using var caller = new CancellationTokenSource();
        var operation = BuildSut(git).ListAssignedOpenReviewsAsync(DefaultConfig, caller.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            pending.TrySetResult([]);
        }
    }

    [Theory]
    [InlineData("iterations", System.Net.HttpStatusCode.Forbidden)]
    [InlineData("revision", System.Net.HttpStatusCode.Unauthorized)]
    [InlineData("iterations", System.Net.HttpStatusCode.TooManyRequests)]
    [InlineData("revision", System.Net.HttpStatusCode.TooManyRequests)]
    public async Task AssignedDiscovery_EnrichmentPreservesTypedAccessAndThrottleFailures(string phase, System.Net.HttpStatusCode status)
    {
        var git = Substitute.For<GitHttpClient>(new Uri("https://dev.azure.com/testorg"), new VssCredentials());
        git.GetPullRequestsByProjectAsync(
                Arg.Any<string>(), Arg.Any<GitPullRequestSearchCriteria>(), Arg.Any<int?>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new List<GitPullRequest> { MakePr(1, Guid.NewGuid()) });
        Exception failure = status == System.Net.HttpStatusCode.TooManyRequests
            ? new MeisterDev.ProPR.Infrastructure.Features.Providers.Common.ProviderThrottledException()
            : new HttpRequestException("Denied", null, status);
        git.GetPullRequestIterationsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), false, null, Arg.Any<CancellationToken>())
            .Returns(_ => phase == "iterations"
                ? Task.FromException<List<GitPullRequestIteration>>(failure)
                : Task.FromResult(new List<GitPullRequestIteration> { new() { Id = 1 } }));
        git.GetPullRequestIterationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<GitPullRequestIteration>(failure));
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => BuildSut(git).ListAssignedOpenReviewsAsync(DefaultConfig));
        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task AssignedDiscovery_FiltersAfterRawPagesAndReachesCandidate237()
    {
        var git = Substitute.For<GitHttpClient>(new Uri("https://dev.azure.com/testorg"), new VssCredentials());
        var repositoryId = Guid.NewGuid();
        git.GetPullRequestsByProjectAsync(
                Arg.Any<string>(), Arg.Any<GitPullRequestSearchCriteria>(), Arg.Any<int?>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call => Enumerable.Range((call.ArgAt<int?>(3) ?? 0) + 1, call.ArgAt<int?>(3) is null or 0 ? 200 : 37)
                .Select(number => new GitPullRequest
                {
                    PullRequestId = number,
                    Repository = new GitRepository { Id = repositoryId, Name = number == 237 ? "selected" : "other" },
                }).ToList());
        git.GetPullRequestIterationsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), false, null, Arg.Any<CancellationToken>())
            .Returns(new List<GitPullRequestIteration>());
        var result = await BuildSut(git).ListAssignedOpenReviewsAsync(DefaultConfig with { RepoFilters = [new(Guid.NewGuid(), "selected", [])] });
        Assert.Equal(237, Assert.Single(result).CodeReview.Number);
        await git.Received(1).GetPullRequestsByProjectAsync(
            Arg.Any<string>(), Arg.Any<GitPullRequestSearchCriteria>(), null, 200, 200, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AssignedDiscovery_IterationCancellationPropagates()
    {
        var git = Substitute.For<GitHttpClient>(new Uri("https://dev.azure.com/testorg"), new VssCredentials());
        git.GetPullRequestsByProjectAsync(
                Arg.Any<string>(), Arg.Any<GitPullRequestSearchCriteria>(), Arg.Any<int?>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new List<GitPullRequest> { MakePr(1, Guid.NewGuid()) });
        git.GetPullRequestIterationsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), false, null, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<List<GitPullRequestIteration>>(new OperationCanceledException()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BuildSut(git).ListAssignedOpenReviewsAsync(DefaultConfig));
    }

    private static readonly Guid DefaultReviewerId = Guid.NewGuid();

    private static readonly CrawlConfigurationDto DefaultConfig = new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        ScmProvider.AzureDevOps,
        "https://dev.azure.com/testorg",
        "TestProject",
        60,
        true,
        DateTimeOffset.UtcNow,
        []);

    private static ReviewerIdentity CreateConfiguredReviewer(
        CrawlConfigurationDto config,
        Guid? reviewerId = null)
    {
        var resolvedReviewerId = reviewerId ?? DefaultReviewerId;
        return new ReviewerIdentity(
            new ProviderHostRef(ScmProvider.AzureDevOps, config.ProviderScopePath),
            resolvedReviewerId.ToString("D"),
            "meister-bot",
            "Meister Bot",
            true);
    }

    private static AdoAssignedPrFetcher BuildSut(GitHttpClient gitClient, IClientRegistry? clientRegistry = null, TimeProvider? timeProvider = null)
    {
        var factory = new VssConnectionFactory(Substitute.For<TokenCredential>());
        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetOperationalConnectionAsync(
                Arg.Any<Guid>(),
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ClientScmConnectionCredentialDto?>(null));
        var reviewerRegistry = clientRegistry ?? Substitute.For<IClientRegistry>();
        if (clientRegistry is null)
        {
            reviewerRegistry.GetReviewerIdentityAsync(DefaultConfig.ClientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
                .Returns(CreateConfiguredReviewer(DefaultConfig));
        }

        var fetcher = new AdoAssignedPrFetcher(
            factory,
            connectionRepository,
            NullLogger<AdoAssignedPrFetcher>.Instance,
            reviewerRegistry,
            timeProvider);
        fetcher.GitClientResolver = (_, _) => Task.FromResult(gitClient);
        return fetcher;
    }

    private static GitPullRequest MakePr(int prId, Guid repoId)
    {
        var pr = new GitPullRequest
        {
            PullRequestId = prId,
            Repository = new GitRepository { Id = repoId },
        };
        return pr;
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_EmptyResult_ReturnsEmptyList()
    {
        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());

        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequest>()));

        var sut = BuildSut(gitClient);
        var result = await sut.ListAssignedOpenReviewsAsync(DefaultConfig);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_IterationFetchFails_SkipsPr()
    {
        var repoId1 = Guid.NewGuid();
        var repoId2 = Guid.NewGuid();

        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());

        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new List<GitPullRequest>
                    {
                        MakePr(11, repoId1),
                        MakePr(22, repoId2),
                    }));

        // First call throws, second succeeds
        gitClient.GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                repoId1.ToString(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException<List<GitPullRequestIteration>>(new Exception("ADO 500")));

        gitClient.GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                repoId2.ToString(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequestIteration> { new() { Id = 2 } }));

        var sut = BuildSut(gitClient);
        var result = await sut.ListAssignedOpenReviewsAsync(DefaultConfig);

        // Only the second PR is included; first is skipped due to exception
        Assert.Single(result);
        Assert.Equal(22, result[0].CodeReview.Number);
    }

    // T035 — missing configured reviewer identity falls back to baseline open-PR discovery

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_MissingConfiguredReviewerIdentity_ReturnsOpenPrs()
    {
        var configWithoutConfiguredReviewer = new CrawlConfigurationDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            ScmProvider.AzureDevOps,
            "https://dev.azure.com/testorg",
            "TestProject",
            60,
            true,
            DateTimeOffset.UtcNow,
            []);
        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewerIdentityAsync(
                configWithoutConfiguredReviewer.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns((ReviewerIdentity?)null);

        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());
        GitPullRequestSearchCriteria? capturedCriteria = null;
        var repoId = Guid.NewGuid();
        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedCriteria = callInfo.ArgAt<GitPullRequestSearchCriteria>(1);
                return Task.FromResult(new List<GitPullRequest> { MakePr(42, repoId) });
            });
        gitClient.GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequestIteration> { new() { Id = 3 } }));

        var sut = BuildSut(gitClient, clientRegistry);
        var result = await sut.ListAssignedOpenReviewsAsync(configWithoutConfiguredReviewer);

        Assert.Single(result);
        Assert.Equal(42, result[0].CodeReview.Number);
        Assert.NotNull(capturedCriteria);
        Assert.Null(capturedCriteria!.ReviewerId);
        Assert.Equal(PullRequestStatus.Active, capturedCriteria.Status);
        await gitClient.Received(1)
            .GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_UsesConfiguredProviderReviewerIdentity()
    {
        var repoId = Guid.NewGuid();
        var providerReviewerId = Guid.NewGuid();
        var providerReviewer = CreateConfiguredReviewer(DefaultConfig, providerReviewerId);

        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewerIdentityAsync(
                DefaultConfig.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns(providerReviewer);
        GitPullRequestSearchCriteria? capturedCriteria = null;

        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());
        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedCriteria = callInfo.ArgAt<GitPullRequestSearchCriteria>(1);
                return Task.FromResult(new List<GitPullRequest> { MakePr(42, repoId) });
            });
        gitClient.GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequestIteration> { new() { Id = 3 } }));

        var sut = BuildSut(gitClient, clientRegistry);

        var result = await sut.ListAssignedOpenReviewsAsync(DefaultConfig);

        Assert.Single(result);
        Assert.Equal(42, result[0].CodeReview.Number);
        Assert.NotNull(capturedCriteria);
        Assert.Equal(providerReviewerId, capturedCriteria!.ReviewerId);
        Assert.Equal(PullRequestStatus.Active, capturedCriteria.Status);
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_TakesMaxIterationId()
    {
        var repoId = Guid.NewGuid();

        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());

        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequest> { MakePr(42, repoId) }));

        gitClient.GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new List<GitPullRequestIteration>
                    {
                        new() { Id = 1 },
                        new() { Id = 5 },
                        new() { Id = 3 },
                    }));

        var sut = BuildSut(gitClient);
        var result = await sut.ListAssignedOpenReviewsAsync(DefaultConfig);

        Assert.Single(result);
        Assert.Equal(5, result[0].RevisionId);
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_TwoPrs_CallsGetIterationsForEach()
    {
        var repoId1 = Guid.NewGuid();
        var repoId2 = Guid.NewGuid();

        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());

        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new List<GitPullRequest>
                    {
                        MakePr(10, repoId1),
                        MakePr(20, repoId2),
                    }));

        gitClient.GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new List<GitPullRequestIteration>
                    {
                        new() { Id = 3 },
                    }));

        var sut = BuildSut(gitClient);
        var result = await sut.ListAssignedOpenReviewsAsync(DefaultConfig);

        Assert.Equal(2, result.Count);
        await gitClient.Received(2)
            .GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_UsesCriteriaWithCorrectReviewerIdAndActiveStatus()
    {
        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());

        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequest>()));

        var sut = BuildSut(gitClient);
        await sut.ListAssignedOpenReviewsAsync(DefaultConfig);

        await gitClient.Received(1)
            .GetPullRequestsByProjectAsync(
                Arg.Is(DefaultConfig.ProviderProjectKey),
                Arg.Is<GitPullRequestSearchCriteria>(c =>
                    c.ReviewerId == DefaultReviewerId &&
                    c.Status == PullRequestStatus.Active),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_WithNullCredentials_LooksUpCredentials()
    {
        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository
            .GetOperationalConnectionAsync(
                DefaultConfig.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ClientScmConnectionCredentialDto?>(null));

        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());
        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequest>()));

        var factory = new VssConnectionFactory(Substitute.For<TokenCredential>());
        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewerIdentityAsync(DefaultConfig.ClientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns(CreateConfiguredReviewer(DefaultConfig));
        var fetcher = new AdoAssignedPrFetcher(
            factory,
            connectionRepository,
            NullLogger<AdoAssignedPrFetcher>.Instance,
            clientRegistry);
        fetcher.GitClientResolver = (_, _) => Task.FromResult(gitClient);

        await fetcher.ListAssignedOpenReviewsAsync(DefaultConfig);

        // Connection lookup still happens once a reviewer identity is configured and crawl proceeds.
        await connectionRepository.Received(1)
            .GetOperationalConnectionAsync(
                DefaultConfig.ClientId,
                Arg.Is<ProviderHostRef>(host =>
                    host.Provider == ScmProvider.AzureDevOps &&
                    host.HostBaseUrl == new ProviderHostRef(ScmProvider.AzureDevOps, DefaultConfig.ProviderScopePath)
                        .HostBaseUrl),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_WithPerClientCredentials_LooksUpCredentials()
    {
        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository
            .GetOperationalConnectionAsync(
                DefaultConfig.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ClientScmConnectionCredentialDto?>(
                    new ClientScmConnectionCredentialDto(
                        Guid.NewGuid(),
                        DefaultConfig.ClientId,
                        ScmProvider.AzureDevOps,
                        DefaultConfig.ProviderScopePath,
                        ScmAuthenticationKind.OAuthClientCredentials,
                        "ado connection",
                        "secret",
                        true)
                    {
                        OAuthTenantId = "tenant",
                        OAuthClientId = "client",
                    }));

        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());
        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequest>()));

        var factory = new VssConnectionFactory(Substitute.For<TokenCredential>());
        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewerIdentityAsync(DefaultConfig.ClientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns(CreateConfiguredReviewer(DefaultConfig));
        var fetcher = new AdoAssignedPrFetcher(
            factory,
            connectionRepository,
            NullLogger<AdoAssignedPrFetcher>.Instance,
            clientRegistry);
        fetcher.GitClientResolver = (_, _) => Task.FromResult(gitClient);

        await fetcher.ListAssignedOpenReviewsAsync(DefaultConfig);

        await connectionRepository.Received(1)
            .GetOperationalConnectionAsync(
                DefaultConfig.ClientId,
                Arg.Is<ProviderHostRef>(host =>
                    host.Provider == ScmProvider.AzureDevOps &&
                    host.HostBaseUrl == new ProviderHostRef(ScmProvider.AzureDevOps, DefaultConfig.ProviderScopePath)
                        .HostBaseUrl),
                Arg.Any<CancellationToken>());
    }

    // T037 — repo filter tests

    private static GitPullRequest MakePrFull(int prId, string repoName, string targetRefName = "refs/heads/main")
    {
        return new GitPullRequest
        {
            PullRequestId = prId,
            Repository = new GitRepository { Id = Guid.NewGuid(), Name = repoName },
            TargetRefName = targetRefName,
        };
    }

    private static GitHttpClient BuildGitClientWithPrs(IReadOnlyList<GitPullRequest> prs)
    {
        var gitClient = Substitute.For<GitHttpClient>(
            new Uri("https://dev.azure.com/testorg"),
            new VssCredentials());
        gitClient.GetPullRequestsByProjectAsync(
                Arg.Any<string>(),
                Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(prs.ToList()));
        gitClient.GetPullRequestIterationsAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<bool?>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<GitPullRequestIteration> { new() { Id = 1 } }));
        return gitClient;
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_EmptyFilterList_ReturnsAllPrs()
    {
        // T037: empty filter = backward compat, all PRs returned
        var config = DefaultConfig with { RepoFilters = [] };
        var prs = new[]
        {
            MakePrFull(1, "repo-a"),
            MakePrFull(2, "repo-b"),
        };
        var sut = BuildSut(BuildGitClientWithPrs(prs));

        var result = await sut.ListAssignedOpenReviewsAsync(config);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_RepoFilterExcludesNonMatchingRepo()
    {
        // T037: filter for "repo-a" only — "repo-b" should be excluded
        var filter = new CrawlRepoFilterDto(Guid.NewGuid(), "repo-a", []);
        var config = DefaultConfig with { RepoFilters = [filter] };
        var prs = new[]
        {
            MakePrFull(1, "repo-a"),
            MakePrFull(2, "repo-b"),
        };
        var sut = BuildSut(BuildGitClientWithPrs(prs));

        var result = await sut.ListAssignedOpenReviewsAsync(config);

        Assert.Single(result);
        Assert.Equal(1, result[0].CodeReview.Number);
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_BranchPatternFilterExcludesNonMatchingBranch()
    {
        // T037: filter for "repo-a" with target branch "main" only
        var filter = new CrawlRepoFilterDto(Guid.NewGuid(), "repo-a", ["main"]);
        var config = DefaultConfig with { RepoFilters = [filter] };
        var prs = new[]
        {
            MakePrFull(1, "repo-a"), // matches
            MakePrFull(2, "repo-a", "refs/heads/develop"), // excluded by branch filter
        };
        var sut = BuildSut(BuildGitClientWithPrs(prs));

        var result = await sut.ListAssignedOpenReviewsAsync(config);

        Assert.Single(result);
        Assert.Equal(1, result[0].CodeReview.Number);
    }

    [Fact]
    public async Task GetAssignedOpenPullRequestsAsync_GlobBranchPattern_MatchesReleaseBranches()
    {
        // T037: glob "release/*" matches "release/2.1"
        var filter = new CrawlRepoFilterDto(Guid.NewGuid(), "repo-a", ["release/*"]);
        var config = DefaultConfig with { RepoFilters = [filter] };
        var prs = new[]
        {
            MakePrFull(1, "repo-a", "refs/heads/release/2.1"), // matches glob
            MakePrFull(2, "repo-a"), // does not match
        };
        var sut = BuildSut(BuildGitClientWithPrs(prs));

        var result = await sut.ListAssignedOpenReviewsAsync(config);

        Assert.Single(result);
        Assert.Equal(1, result[0].CodeReview.Number);
    }
}
