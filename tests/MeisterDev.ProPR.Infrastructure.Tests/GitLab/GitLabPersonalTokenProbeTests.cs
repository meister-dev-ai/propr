// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Discovery;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

public sealed class GitLabPersonalTokenProbeTests
{
    private static readonly ProviderHostRef Host = new(ScmProvider.GitLab, "https://gitlab.example.com");

    // A client can cover a user namespace as its organization. GitLab answers 404 for that name on the group endpoint
    // and lists the projects of the user's namespace that the token's account can see under /users/:user_id/projects.
    [Fact]
    public async Task CheckAsync_NamespaceOfAnotherUser_ReportsTheUsersProjectsTheTokenReaches()
    {
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "alice" }),
                "https://gitlab.example.com/api/v4/users/bob/projects?per_page=100&page=1&simple=true" => GitLabTestHelpers.CreateJsonResponse(
                    new[]
                    {
                        new { id = 71, path_with_namespace = "bob/tools", @namespace = new { full_path = "bob" } },
                        new { id = 72, path_with_namespace = "bob/private-notes", @namespace = new { full_path = "bob" } },
                    }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new GitLabDiscoveryService(
            new GitLabConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var check = await sut.CheckAsync(Host, "https://gitlab.example.com/bob", "alice-token", CancellationToken.None);

        Assert.Equal("alice", check.AccountLogin);
        Assert.Equal(["71", "72"], check.Repositories.Select(repository => repository.ExternalRepositoryId).Order());
    }

    // A token check that ends early would leave projects the token reaches out of the selection.
    [Fact]
    public async Task CheckAsync_EmptyPageWithANextPage_IsRefusedAsIncomplete()
    {
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "alice" }),
                "https://gitlab.example.com/api/v4/users/bob/projects?per_page=100&page=1&simple=true" => WithNextPage(
                    GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>())),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new GitLabDiscoveryService(
            new GitLabConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CheckAsync(Host, "https://gitlab.example.com/bob", "alice-token", CancellationToken.None));

        Assert.Contains("GitLab's project listing for bob", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_NameThatIsNeitherAGroupNorAUser_IsRefused()
    {
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "alice" }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new GitLabDiscoveryService(
            new GitLabConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CheckAsync(Host, "https://gitlab.example.com/ghost", "alice-token", CancellationToken.None));

        Assert.Contains("no group and no user named ghost", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_Group_ListsTheGroupsProjectsWithoutAskingForAUser()
    {
        var requested = new List<string>();
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
        {
            requested.Add(request.RequestUri!.AbsoluteUri);
            return request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "alice" }),
                "https://gitlab.example.com/api/v4/groups/acme/projects?per_page=100&page=1&include_subgroups=true&simple=true" =>
                    GitLabTestHelpers.CreateJsonResponse(new[] { new { id = 11, path_with_namespace = "acme/shop", @namespace = new { full_path = "acme" } } }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var sut = new GitLabDiscoveryService(
            new GitLabConnectionVerifier(Substitute.For<IClientScmConnectionRepository>(), httpClientFactory),
            httpClientFactory);

        var check = await sut.CheckAsync(Host, "https://gitlab.example.com/acme", "alice-token", CancellationToken.None);

        Assert.Equal("acme/shop", Assert.Single(check.Repositories).ProjectPath);
        Assert.DoesNotContain(requested, uri => uri.Contains("/users/", StringComparison.Ordinal));
    }

    private static HttpResponseMessage WithNextPage(HttpResponseMessage response)
    {
        response.Headers.TryAddWithoutValidation("X-Next-Page", "2");
        return response;
    }
}
