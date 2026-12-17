// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Providers.Common;

public sealed class ProviderPullRequestFetcherTests
{
    [Fact]
    public async Task FetchAsync_MatchedGitLabConnection_DelegatesToGitLabFetcher()
    {
        var clientId = Guid.NewGuid();
        var gitLabFetcher = Substitute.For<IProviderPullRequestFetcher>();
        gitLabFetcher.Provider.Returns(ScmProvider.GitLab);

        var azureFetcher = Substitute.For<IProviderPullRequestFetcher>();
        azureFetcher.Provider.Returns(ScmProvider.AzureDevOps);

        var expected = new PullRequest(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            "propr",
            42,
            1,
            "Provider adapters",
            null,
            "feature/providers",
            "main",
            []);

        gitLabFetcher.FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(expected);

        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetByClientIdAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmConnectionDto(
                    Guid.NewGuid(),
                    clientId,
                    ScmProvider.GitLab,
                    "https://gitlab.example.com",
                    ScmAuthenticationKind.PersonalAccessToken,
                    "GitLab",
                    true,
                    "verified",
                    DateTimeOffset.UtcNow,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var sut = new ProviderPullRequestFetcher([azureFetcher, gitLabFetcher], LocalScmPolicies.Policies, connectionRepository);

        var result = await sut.FetchAsync(
            "https://gitlab.example.com/acme/platform",
            "acme/platform",
            "101",
            42,
            1,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Same(expected, result);
        await gitLabFetcher.Received(1)
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                clientId,
                Arg.Any<CancellationToken>());
        await azureFetcher.DidNotReceiveWithAnyArgs().FetchAsync(default!, default!, default!, default, default);
    }
}

public sealed class ProviderReviewContextToolsFactoryTests
{
    [Fact]
    public void Create_GitHubReview_DelegatesToGitHubFactory()
    {
        var gitHubFactory = Substitute.For<IProviderReviewContextToolsFactory>();
        gitHubFactory.Provider.Returns(ScmProvider.GitHub);
        var expectedTools = Substitute.For<IReviewContextTools>();
        gitHubFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(expectedTools);

        var gitLabFactory = Substitute.For<IProviderReviewContextToolsFactory>();
        gitLabFactory.Provider.Returns(ScmProvider.GitLab);

        var sut = new ProviderReviewContextToolsFactory([gitLabFactory, gitHubFactory]);
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var request = new ReviewContextToolsRequest(
            review,
            "feature/providers",
            7,
            Guid.NewGuid(),
            null,
            host.HostBaseUrl);

        var result = sut.Create(request);

        Assert.Same(expectedTools, result);
        gitHubFactory.Received(1).Create(request);
        gitLabFactory.DidNotReceiveWithAnyArgs().Create(default!);
    }
}

public sealed class ProviderReviewWorkspaceRemoteResolverTests
{
    [Fact]
    public async Task ResolveAsync_GitHubRequest_DelegatesToGitHubResolver()
    {
        var gitHubResolver = Substitute.For<IProviderReviewWorkspaceRemoteResolver>();
        gitHubResolver.Provider.Returns(ScmProvider.GitHub);
        var expected = new ReviewWorkspaceRemoteRef(
            ScmProvider.GitHub,
            "https://github.com/acme/propr.git",
            [],
            "repo-key",
            "credential-key",
            true);
        gitHubResolver.ResolveAsync(Arg.Any<ReviewRepositoryWorkspaceRequest>(), Arg.Any<CancellationToken>())
            .Returns(expected);

        var gitLabResolver = Substitute.For<IProviderReviewWorkspaceRemoteResolver>();
        gitLabResolver.Provider.Returns(ScmProvider.GitLab);

        var sut = new ProviderReviewWorkspaceRemoteResolver([gitLabResolver, gitHubResolver]);
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var request = new ReviewRepositoryWorkspaceRequest(
            Guid.NewGuid(),
            Guid.NewGuid(),
            ScmProvider.GitHub,
            host.HostBaseUrl,
            repository,
            42,
            new ReviewRevision("head-sha", "base-sha", null, null, null),
            "feature/providers",
            "main");

        var result = await sut.ResolveAsync(request, CancellationToken.None);

        Assert.Same(expected, result);
        await gitHubResolver.Received(1).ResolveAsync(request, Arg.Any<CancellationToken>());
        await gitLabResolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
    }
}

public sealed class ProviderReviewerThreadStatusFetcherTests
{
    [Fact]
    public async Task GetReviewerThreadStatusesAsync_MatchedGitHubConnection_DelegatesToGitHubProvider()
    {
        var clientId = Guid.NewGuid();
        var gitHubFetcher = Substitute.For<IProviderReviewerThreadStatusFetcher>();
        gitHubFetcher.Provider.Returns(ScmProvider.GitHub);
        gitHubFetcher.GetReviewerThreadStatusesAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<ThreadOwnershipResolver>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new PrThreadStatusEntry("17", "Active", "src/Fetcher.cs", "meister-dev: Please revisit this.", 1),
            ]);

        var azureFetcher = Substitute.For<IProviderReviewerThreadStatusFetcher>();
        azureFetcher.Provider.Returns(ScmProvider.AzureDevOps);

        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetByClientIdAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmConnectionDto(
                    Guid.NewGuid(),
                    clientId,
                    ScmProvider.GitHub,
                    "https://github.example.com",
                    ScmAuthenticationKind.PersonalAccessToken,
                    "GitHub",
                    true,
                    "verified",
                    DateTimeOffset.UtcNow,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var sut = new ProviderReviewerThreadStatusFetcher([azureFetcher, gitHubFetcher], LocalScmPolicies.Policies, connectionRepository);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.example.com/acme/propr",
            "acme",
            "101",
            42,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        Assert.Single(result);
        await gitHubFetcher.Received(1)
            .GetReviewerThreadStatusesAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                42,
                Arg.Any<ThreadOwnershipResolver>(),
                clientId,
                Arg.Any<CancellationToken>());
        await azureFetcher.DidNotReceiveWithAnyArgs()
            .GetReviewerThreadStatusesAsync(default!, default!, default!, default, default, default);
    }
}
