// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Discovery;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

public sealed class GitHubDiscoveryServiceTests
{
    [Fact]
    public async Task ListScopesAsync_IncludesAuthenticatedUserAndOrganizations()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/user/orgs?per_page=100&page=1" => CreateJsonResponse(
                new[]
                {
                    new { login = "acme" },
                    new { login = "platform" },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var scopes = await sut.ListScopesAsync(clientId, host);

        Assert.Equal(["acme", "meister-dev", "platform"], scopes);
    }

    // A connection is verified before it is activated, so the verification reads the inactive connection by its ID and
    // checks its stored token with the requests of the scope listing.
    [Fact]
    public async Task VerifyConnectionAsync_InactiveConnection_ChecksItsStoredCredentials()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connection = new ClientScmConnectionCredentialDto(
            Guid.NewGuid(), clientId, ScmProvider.GitHub, host.HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "GitHub",
            "ghp_inactive", false);
        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetConnectionForVerificationAsync(clientId, connection.Id, Arg.Any<CancellationToken>()).Returns(connection);
        var requests = new List<(string Uri, string? Credential)>();
        var httpClientFactory = CreateHttpClientFactory(request =>
        {
            requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
            return request.RequestUri.AbsoluteUri switch
            {
                "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
                "https://api.github.com/user/orgs?per_page=100&page=1" => CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        await sut.VerifyConnectionAsync(new ConnectionDiscoveryContext(clientId, connection.Id, host));

        Assert.Contains(requests, call => call.Uri == "https://api.github.com/user");
        Assert.Contains(requests, call => call.Uri == "https://api.github.com/user/orgs?per_page=100&page=1");
        Assert.All(requests, call => Assert.Equal("Bearer ghp_inactive", call.Credential));
        await connectionRepository.DidNotReceiveWithAnyArgs().GetOperationalConnectionByIdAsync(default, default);
        await connectionRepository.DidNotReceiveWithAnyArgs().GetOperationalConnectionAsync(default, default!);
    }

    [Fact]
    public async Task ListRepositoriesAsync_PersonalScope_ReturnsNormalizedRepositoryReferences()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/user/repos?per_page=100&page=1&affiliation=owner,collaborator,organization_member" =>
                CreateJsonResponse(
                    new[]
                    {
                        new { id = 101, full_name = "meister-dev/propr", owner = new { login = "meister-dev" } },
                        new { id = 102, full_name = "meister-dev/another", owner = new { login = "meister-dev" } },
                    }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var repositories = await sut.ListRepositoriesAsync(clientId, host, "meister-dev");

        Assert.Equal(2, repositories.Count);
        Assert.Equal("101", repositories[0].ExternalRepositoryId);
        Assert.Equal("meister-dev/propr", repositories[0].ProjectPath);
    }

    // For the account's own scope the probe reads /user/repos, which also lists repositories of organizations and other
    // users on which the account collaborates. A personal token stored for the account covers only its own repositories.
    [Fact]
    public async Task CheckAsync_ScopeOfTheAccountItself_ReportsOnlyTheAccountsOwnRepositories()
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "alice" }),
            "https://api.github.com/user/repos?per_page=100&page=1&affiliation=owner,collaborator,organization_member" =>
                CreateJsonResponse(
                    new[]
                    {
                        new { id = 101, full_name = "alice/notes", owner = new { login = "alice" } },
                        new { id = 201, full_name = "acme/shop", owner = new { login = "acme" } },
                        new { id = 301, full_name = "bob/tools", owner = new { login = "bob" } },
                    }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var check = await sut.CheckAsync(host, "https://github.com/alice", "alice-token", CancellationToken.None);

        Assert.Equal("alice", check.AccountLogin);
        Assert.Equal("101", Assert.Single(check.Repositories).ExternalRepositoryId);
        Assert.Empty(connectionRepository.ReceivedCalls());
    }

    // A client can cover a user account as its organization. GitHub answers 404 for that name on the organization
    // endpoint, lists the user's public repositories under /users/{username}/repos, and lists a private repository of the
    // user only under /user/repos of an account that collaborates on it.
    [Fact]
    public async Task CheckAsync_ScopeOfAnotherUser_ReportsTheUsersPublicRepositoriesAndThoseTheAccountCollaboratesOn()
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "alice" }),
            "https://api.github.com/users/bob/repos?per_page=100&page=1&type=owner" => CreateJsonResponse(
                new[]
                {
                    new { id = 102, full_name = "bob/site", owner = new { login = "bob" } },
                    new { id = 301, full_name = "bob/tools", owner = new { login = "bob" } },
                }),
            "https://api.github.com/user/repos?per_page=100&page=1&affiliation=collaborator" => CreateJsonResponse(
                new[]
                {
                    new { id = 301, full_name = "bob/tools", owner = new { login = "bob" } },
                    new { id = 302, full_name = "bob/private-notes", owner = new { login = "bob" } },
                    new { id = 201, full_name = "acme/shop", owner = new { login = "acme" } },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var check = await sut.CheckAsync(host, "https://github.com/bob", "alice-token", CancellationToken.None);

        Assert.Equal("alice", check.AccountLogin);
        Assert.Equal(["102", "301", "302"], check.Repositories.Select(repository => repository.ExternalRepositoryId).Order());
    }

    // A token check that ends early would leave repositories the token reaches out of the selection. An empty page
    // that still links to a next page is therefore a failed listing.
    [Fact]
    public async Task CheckAsync_EmptyPageWithANextLink_IsRefusedAsIncomplete()
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "alice" }),
            "https://api.github.com/users/bob/repos?per_page=100&page=1&type=owner" => CreateJsonResponse(
                new[] { new { id = 102, full_name = "bob/site", owner = new { login = "bob" } } }),
            "https://api.github.com/user/repos?per_page=100&page=1&affiliation=collaborator" => WithNextLink(CreateJsonResponse(Array.Empty<object>())),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CheckAsync(host, "https://github.com/bob", "alice-token", CancellationToken.None));

        Assert.Contains("GitHub's repository listing for bob", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_ScopeThatIsNeitherAnOrganizationNorAUser_IsRefused()
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "alice" }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CheckAsync(host, "https://github.com/ghost", "alice-token", CancellationToken.None));

        Assert.Contains("no organization and no user named ghost", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListScopesAsync_AppInstallation_ReturnsInstallationOwnersAndAccountLogin()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = GitHubAppTestHelpers.CreateAppInstallationConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/app/installations/789012" => CreateJsonResponse(new { account = new { login = "acme-platform" } }),
            "https://api.github.com/app/installations/789012/access_tokens" => CreateAccessTokenResponse(),
            "https://api.github.com/installation/repositories?per_page=100&page=1" => CreateJsonResponse(
                new
                {
                    repositories = new object[]
                    {
                        new { id = 101, full_name = "acme/propr", owner = new { login = "acme" } },
                        new { id = 102, full_name = "platform/tools", owner = new { login = "platform" } },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var scopes = await sut.ListScopesAsync(clientId, host);

        Assert.Equal(["acme", "acme-platform", "platform"], scopes);
    }

    [Fact]
    public async Task ListRepositoriesAsync_AppInstallationScope_ReturnsInstallationRepositories()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = GitHubAppTestHelpers.CreateAppInstallationConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/app/installations/789012" => CreateJsonResponse(new { account = new { login = "acme-platform" } }),
            "https://api.github.com/app/installations/789012/access_tokens" => CreateAccessTokenResponse(),
            "https://api.github.com/installation/repositories?per_page=100&page=1" => CreateJsonResponse(
                new
                {
                    repositories = new object[]
                    {
                        new { id = 101, full_name = "acme/propr", owner = new { login = "acme" } },
                        new { id = 202, full_name = "platform/tooling", owner = new { login = "platform" } },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubDiscoveryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var repositories = await sut.ListRepositoriesAsync(clientId, host, "platform");

        var repository = Assert.Single(repositories);
        Assert.Equal("202", repository.ExternalRepositoryId);
        Assert.Equal("platform", repository.OwnerOrNamespace);
        Assert.Equal("platform/tooling", repository.ProjectPath);
    }

    private static IClientScmConnectionRepository CreateConnectionRepository(Guid clientId, ProviderHostRef host)
    {
        var repository = Substitute.For<IClientScmConnectionRepository>();
        repository.GetOperationalConnectionAsync(clientId, host, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    Guid.NewGuid(),
                    clientId,
                    ScmProvider.GitHub,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken,
                    "GitHub",
                    "ghp_test",
                    true));
        return repository;
    }

    private static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("GitHubProvider").Returns(new HttpClient(new StubHttpMessageHandler(responder)));
        return factory;
    }

    private static HttpResponseMessage WithNextLink(HttpResponseMessage response)
    {
        response.Headers.TryAddWithoutValidation("Link", "<https://api.github.com/user/repos?page=2>; rel=\"next\"");
        return response;
    }

    private static HttpResponseMessage CreateJsonResponse<T>(T payload)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload)),
        };
    }

    private static HttpResponseMessage CreateAccessTokenResponse()
    {
        return CreateJsonResponse(
            new
            {
                token = "installation-token",
                expires_at = DateTimeOffset.UtcNow.AddHours(1),
            });
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
