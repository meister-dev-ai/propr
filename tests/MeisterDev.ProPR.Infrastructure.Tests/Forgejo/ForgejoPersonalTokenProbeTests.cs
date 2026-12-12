// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Discovery;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

public sealed class ForgejoPersonalTokenProbeTests
{
    private static readonly ProviderHostRef Host = new(ScmProvider.Forgejo, "https://codeberg.example.com");

    [Fact]
    public async Task CheckAsync_AcceptedToken_ReportsTheAccountAndTheOrganizationsRepositoriesWithTheGivenToken()
    {
        var credentials = new List<string?>();
        var connections = Substitute.For<IClientScmConnectionRepository>();
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
        {
            credentials.Add(request.Headers.Authorization?.ToString());
            return request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "alice" }),
                "https://codeberg.example.com/api/v1/orgs/acme/repos?limit=100" => ForgejoTestHelpers.CreateJsonResponse(
                    new[] { new { id = 101, full_name = "acme/shop", owner = new { login = "acme" } } }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var sut = new ForgejoDiscoveryService(new ForgejoConnectionVerifier(connections, httpClientFactory), httpClientFactory);

        var check = await sut.CheckAsync(Host, "https://codeberg.example.com/acme", "alice-token", CancellationToken.None);

        Assert.Equal("alice", check.AccountLogin);
        var repository = Assert.Single(check.Repositories);
        Assert.Equal("101", repository.ExternalRepositoryId);
        Assert.Equal("acme/shop", repository.ProjectPath);
        Assert.Equal("shop", repository.DisplayName);
        Assert.All(credentials, credential => Assert.Equal("token alice-token", credential));
        Assert.Empty(connections.ReceivedCalls());
    }

    // For the account's own scope the probe reads /user/repos, which also lists the repositories of organizations and
    // other users on which the account collaborates. A token stored for the account covers only its own repositories.
    [Fact]
    public async Task CheckAsync_ScopeOfTheAccountItself_ReportsOnlyTheAccountsOwnRepositories()
    {
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "alice" }),
                "https://codeberg.example.com/api/v1/user/repos?limit=100" => ForgejoTestHelpers.CreateJsonResponse(
                    new[]
                    {
                        new { id = 11, full_name = "alice/notes", owner = new { login = "alice" } },
                        new { id = 101, full_name = "acme/shop", owner = new { login = "acme" } },
                        new { id = 301, full_name = "bob/tools", owner = new { login = "bob" } },
                    }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var check = await sut.CheckAsync(Host, "https://codeberg.example.com/alice", "alice-token", CancellationToken.None);

        Assert.Equal("alice/notes", Assert.Single(check.Repositories).ProjectPath);
    }

    [Fact]
    public async Task CheckAsync_OrganizationTheTokenCannotSee_IsRefused()
    {
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "alice" }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CheckAsync(Host, "https://codeberg.example.com/hidden", "alice-token", CancellationToken.None));

        Assert.Contains("no organization and no user named hidden", error.Message, StringComparison.Ordinal);
    }

    // A client can cover a user account as its organization. Forgejo answers 404 for that name on the organization
    // endpoint and lists the user's repositories that the signed-in account can access under /users/{username}/repos.
    [Fact]
    public async Task CheckAsync_ScopeOfAnotherUser_ReportsTheUsersRepositoriesTheTokenReaches()
    {
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "alice" }),
                "https://codeberg.example.com/api/v1/users/bob/repos?limit=100" => ForgejoTestHelpers.CreateJsonResponse(
                    new[]
                    {
                        new { id = 301, full_name = "bob/tools", owner = new { login = "bob" } },
                        new { id = 302, full_name = "bob/private-notes", owner = new { login = "bob" } },
                    }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var check = await sut.CheckAsync(Host, "https://codeberg.example.com/bob", "alice-token", CancellationToken.None);

        Assert.Equal("alice", check.AccountLogin);
        Assert.Equal(["bob/private-notes", "bob/tools"], check.Repositories.Select(repository => repository.ProjectPath).Order());
    }

    // A token check that ends early would leave repositories the token reaches out of the selection.
    [Fact]
    public async Task CheckAsync_EmptyPageBeforeTheTotal_IsRefusedAsIncomplete()
    {
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "alice" }),
                "https://codeberg.example.com/api/v1/users/bob/repos?limit=100" => WithTotal(
                    ForgejoTestHelpers.CreateJsonResponse(new[] { new { id = 301, full_name = "bob/tools", owner = new { login = "bob" } } }),
                    3),
                "https://codeberg.example.com/api/v1/users/bob/repos?page=2&limit=100" => WithTotal(
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                    3),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CheckAsync(Host, "https://codeberg.example.com/bob", "alice-token", CancellationToken.None));

        Assert.Contains("Forgejo's repository listing for bob", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_RefusedToken_IsRefused()
    {
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CheckAsync(Host, "https://codeberg.example.com/acme", "revoked", CancellationToken.None));
    }

    [Theory]
    [InlineData("https://codeberg.example.com", "https://codeberg.example.com/acme", "acme")]
    [InlineData("https://codeberg.example.com", "https://codeberg.example.com/acme/", "acme")]
    [InlineData("https://gitlab.example.com", "https://gitlab.example.com/group/subgroup", "group/subgroup")]
    [InlineData("https://codeberg.example.com", "acme", "acme")]
    public void ReadOwner_OrganizationScope_ReturnsThePathBelowTheHost(string host, string scope, string expected)
    {
        Assert.Equal(expected, PersonalTokenCredentials.ReadOwner(new ProviderHostRef(ScmProvider.Forgejo, host), scope));
    }

    // A GitLab group covers the projects of its subgroups, and a group whose name starts with the same letters is
    // another owner.
    [Fact]
    public void ToRepositoriesOf_KeepsTheRepositoriesBelowTheOwnerIncludingNestedGroups()
    {
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        RepositoryRef[] discovered =
        [
            new(host, "1", "group", "group/api", "api"),
            new(host, "2", "group/sub", "Group/sub/web", "web"),
            new(host, "3", "group-two", "group-two/api", "api"),
            new(host, "4", "other", "other/group", "group"),
        ];

        var repositories = PersonalTokenCredentials.ToRepositoriesOf("group", discovered);

        Assert.Equal(["1", "2"], repositories.Select(repository => repository.ExternalRepositoryId));
    }

    private static HttpResponseMessage WithTotal(HttpResponseMessage response, int total)
    {
        response.Headers.TryAddWithoutValidation("X-Total-Count", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }
}
