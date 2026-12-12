// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

public sealed class PullRequestIndexRepositoryEnumeratorTests
{
    private const string ForgejoHost = "https://git.example.com";
    private const string AdoHost = "https://dev.azure.com";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IClientScmScopeRepository _scopes = Substitute.For<IClientScmScopeRepository>();
    private readonly IScmProviderRegistry _registry = Substitute.For<IScmProviderRegistry>();

    [Fact]
    public async Task OrganizationScopeOfAProviderWithoutProjects_ListsItsRepositoriesWithTheHostAndOwnerAsCoordinates()
    {
        var connection = this.Connection(ScmProvider.Forgejo, ForgejoHost);
        var discovery = this.Discovery(ScmProvider.Forgejo, projectLabel: null);
        discovery.ListRepositoriesAsync(Arg.Any<ConnectionDiscoveryContext>(), ForgejoHost, "acme", Arg.Any<CancellationToken>())
            .Returns(
            [
                Repo(ForgejoHost, ScmProvider.Forgejo, "7", "acme", "acme/shop", "shop"),
                Repo(ForgejoHost, ScmProvider.Forgejo, "8", "acme", "acme/billing", "billing")
            ]);
        this.Arrange([connection], (connection.Id, [this.Scope(connection.Id, "organization", "acme", $"{ForgejoHost}/acme")]));

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        Assert.Null(result.Failure);
        Assert.Equal(new[] { "acme/billing", "acme/shop" }, result.Repositories.Select(repository => repository.DisplayPath).Order());
        Assert.All(
            result.Repositories, repository =>
            {
                Assert.Equal(ForgejoHost, repository.ProviderScopePath);
                Assert.Equal("acme", repository.ProviderProjectKey);
                Assert.Equal(connection.Id, repository.ConnectionId);
            });
    }

    [Fact]
    public async Task OrganizationScopeOfAzureDevOps_RecordsTheProjectOfEachRepository_AndShowsTheProjectName()
    {
        var connection = this.Connection(ScmProvider.AzureDevOps, AdoHost);
        var discovery = this.Discovery(ScmProvider.AzureDevOps, projectLabel: "Project");
        var scope = this.Scope(connection.Id, "organization", "meister", $"{AdoHost}/meister");
        var admin = this.AdminDiscovery();
        admin.ListProjectOptionsAsync(this._clientId, scope.Id, Arg.Any<CancellationToken>(), connection.Id)
            .Returns([new ScmDiscoveryProjectOption(scope.Id, "project-guid", "Platform")]);
        admin.ListSourceOptionsAsync(this._clientId, scope.Id, "project-guid", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), connection.Id)
            .Returns([RepositoryOption("repo-guid", "propr")]);
        discovery.GetConfigurationCoordinates(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<ConnectionDiscoveryScope>(), "project-guid")
            .Returns(new ConnectionDiscoveryCoordinates(scope.Id, $"{AdoHost}/meister", "project-guid"));
        this.Arrange([connection], (connection.Id, [scope]));

        var repository = Assert.Single((await this.Enumerator().ListAsync(this._clientId, default)).Repositories);

        Assert.Equal($"{AdoHost}/meister", repository.ProviderScopePath);
        Assert.Equal("project-guid", repository.ProviderProjectKey);
        Assert.Equal("repo-guid", repository.RepositoryId);
        Assert.Equal("Platform", repository.OwnerDisplayName);
        Assert.Equal("Platform/propr", repository.DisplayPath);
        Assert.Equal(connection.Id, repository.ConnectionId);
    }

    [Fact]
    public async Task TwoAzureDevOpsConnectionsWithTheSameOrganization_EachListWithTheirOwnScopeAndCredentials()
    {
        var first = this.Connection(ScmProvider.AzureDevOps, AdoHost);
        var second = this.Connection(ScmProvider.AzureDevOps, AdoHost);
        var discovery = this.Discovery(ScmProvider.AzureDevOps, projectLabel: "Project");
        var firstScope = this.Scope(first.Id, "organization", "meister", $"{AdoHost}/meister");
        var secondScope = this.Scope(second.Id, "organization", "meister", $"{AdoHost}/meister");
        var admin = this.AdminDiscovery();
        admin.ListProjectOptionsAsync(this._clientId, firstScope.Id, Arg.Any<CancellationToken>(), first.Id)
            .Returns([new ScmDiscoveryProjectOption(firstScope.Id, "project-a", "Alpha")]);
        admin.ListProjectOptionsAsync(this._clientId, secondScope.Id, Arg.Any<CancellationToken>(), second.Id)
            .Returns([new ScmDiscoveryProjectOption(secondScope.Id, "project-b", "Beta")]);
        admin.ListSourceOptionsAsync(this._clientId, firstScope.Id, "project-a", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), first.Id)
            .Returns([RepositoryOption("repo-a", "shop")]);
        admin.ListSourceOptionsAsync(this._clientId, secondScope.Id, "project-b", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), second.Id)
            .Returns([RepositoryOption("repo-b", "billing")]);
        discovery.GetConfigurationCoordinates(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<ConnectionDiscoveryScope>(), Arg.Any<string>())
            .Returns(call => new ConnectionDiscoveryCoordinates(
                call.Arg<ConnectionDiscoveryScope>().SavedScopeId, $"{AdoHost}/meister", call.ArgAt<string>(2)));
        this.Arrange([first, second], (first.Id, [firstScope]), (second.Id, [secondScope]));

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        Assert.Null(result.Failure);
        Assert.Equal(
            new[] { ("repo-a", first.Id), ("repo-b", second.Id) },
            result.Repositories.Select(repository => (repository.RepositoryId, repository.ConnectionId)).Order());
        await discovery.DidNotReceive().ListRepositoriesAsync(Arg.Any<Guid>(), Arg.Any<ProviderHostRef>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DisabledScopesAndInactiveConnections_AreSkipped_AndARepositoryScopeAddsItsRepository()
    {
        var active = this.Connection(ScmProvider.Forgejo, ForgejoHost);
        var inactive = this.Connection(ScmProvider.Forgejo, ForgejoHost) with { IsActive = false };
        var discovery = this.Discovery(ScmProvider.Forgejo, projectLabel: null);
        discovery.ListRepositoriesAsync(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([Repo(ForgejoHost, ScmProvider.Forgejo, "7", "acme", "acme/disabled", "disabled")]);
        this.Arrange(
            [active, inactive],
            (active.Id,
            [
                this.Scope(active.Id, "organization", "acme", $"{ForgejoHost}/acme") with { IsEnabled = false },
                this.Scope(active.Id, "repository", "42", "acme/shop")
            ]),
            (inactive.Id, [this.Scope(inactive.Id, "repository", "43", "acme/billing")]));

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        var repository = Assert.Single(result.Repositories);
        Assert.Null(result.Failure);
        Assert.Equal("42", repository.RepositoryId);
        Assert.Equal("acme", repository.ProviderProjectKey);
        Assert.Equal("shop", repository.RepositoryName);
        await discovery.DidNotReceive().ListRepositoriesAsync(
            Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await this._scopes.DidNotReceive().GetByConnectionIdAsync(this._clientId, inactive.Id, Arg.Any<CancellationToken>());
    }

    // An organization scope and a repository scope list the same repository once, with the identifiers of both scopes, so
    // the repository stays reachable through the other scope when an administrator disables one of them.
    [Fact]
    public async Task ARepositoryThatTwoScopesList_IsListedOnceWithTheIdentifiersOfBothScopes()
    {
        var connection = this.Connection(ScmProvider.Forgejo, ForgejoHost);
        var discovery = this.Discovery(ScmProvider.Forgejo, projectLabel: null);
        discovery.ListRepositoriesAsync(Arg.Any<ConnectionDiscoveryContext>(), ForgejoHost, "acme", Arg.Any<CancellationToken>())
            .Returns([Repo(ForgejoHost, ScmProvider.Forgejo, "42", "acme", "acme/shop", "shop")]);
        var organization = this.Scope(connection.Id, "organization", "acme", $"{ForgejoHost}/acme");
        var repositoryScope = this.Scope(connection.Id, "repository", "42", "acme/shop");
        this.Arrange([connection], (connection.Id, [organization, repositoryScope]));

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        var repository = Assert.Single(result.Repositories);
        Assert.Equal("42", repository.RepositoryId);
        Assert.NotNull(repository.ScopeIds);
        Assert.Equal(new[] { organization.Id, repositoryScope.Id }.Order(), repository.ScopeIds.Order());
    }

    [Fact]
    public async Task AScopeThatFails_IsReported_AndTheOtherScopesAreStillListed()
    {
        var connection = this.Connection(ScmProvider.Forgejo, ForgejoHost);
        var discovery = this.Discovery(ScmProvider.Forgejo, projectLabel: null);
        discovery.ListRepositoriesAsync(Arg.Any<ConnectionDiscoveryContext>(), ForgejoHost, "broken", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Forgejo answered 500."));
        discovery.ListRepositoriesAsync(Arg.Any<ConnectionDiscoveryContext>(), ForgejoHost, "acme", Arg.Any<CancellationToken>())
            .Returns([Repo(ForgejoHost, ScmProvider.Forgejo, "7", "acme", "acme/shop", "shop")]);
        this.Arrange(
            [connection],
            (connection.Id,
            [
                this.Scope(connection.Id, "organization", "broken", $"{ForgejoHost}/broken"),
                this.Scope(connection.Id, "organization", "acme", $"{ForgejoHost}/acme")
            ]));

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        Assert.Equal("acme/shop", Assert.Single(result.Repositories).DisplayPath);
        Assert.Contains("Forgejo answered 500.", result.Failure);
    }

    [Fact]
    public async Task AnAzureDevOpsProjectThatFails_IsReported_AndTheOtherProjectsOfTheScopeAreStillListed()
    {
        var connection = this.Connection(ScmProvider.AzureDevOps, AdoHost);
        var discovery = this.Discovery(ScmProvider.AzureDevOps, projectLabel: "Project");
        var scope = this.Scope(connection.Id, "organization", "meister", $"{AdoHost}/meister");
        var admin = this.AdminDiscovery();
        admin.ListProjectOptionsAsync(this._clientId, scope.Id, Arg.Any<CancellationToken>(), connection.Id)
            .Returns(
            [
                new ScmDiscoveryProjectOption(scope.Id, "project-a", "Alpha"),
                new ScmDiscoveryProjectOption(scope.Id, "project-b", "Beta"),
                new ScmDiscoveryProjectOption(scope.Id, "project-c", "Gamma")
            ]);
        admin.ListSourceOptionsAsync(this._clientId, scope.Id, "project-a", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), connection.Id)
            .Returns([RepositoryOption("repo-a", "shop")]);
        admin.ListSourceOptionsAsync(this._clientId, scope.Id, "project-b", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), connection.Id)
            .ThrowsAsync(new InvalidOperationException("Azure DevOps answered 403."));
        admin.ListSourceOptionsAsync(this._clientId, scope.Id, "project-c", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), connection.Id)
            .Returns([RepositoryOption("repo-c", "billing")]);
        discovery.GetConfigurationCoordinates(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<ConnectionDiscoveryScope>(), Arg.Any<string>())
            .Returns(call => new ConnectionDiscoveryCoordinates(scope.Id, $"{AdoHost}/meister", call.ArgAt<string>(2)));
        this.Arrange([connection], (connection.Id, [scope]));

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        Assert.Equal(new[] { "repo-a", "repo-c" }, result.Repositories.Select(repository => repository.RepositoryId).Order());
        Assert.Equal("The repositories of meister/Beta could not be listed: Azure DevOps answered 403.", result.Failure);
    }

    private static RepositoryRef Repo(string host, ScmProvider provider, string id, string owner, string path, string name) =>
        new(new ProviderHostRef(provider, host), id, owner, path, name);

    private static ScmDiscoverySourceOption RepositoryOption(string id, string name) =>
        new("repository", new CanonicalSourceReferenceDto("azureDevOps", id), name, "main");

    private IProviderAdminDiscoveryService AdminDiscovery()
    {
        var admin = Substitute.For<IProviderAdminDiscoveryService>();
        admin.Provider.Returns(ScmProvider.AzureDevOps);
        this._registry.GetProviderAdminDiscoveryService(ScmProvider.AzureDevOps).Returns(admin);
        return admin;
    }

    private PullRequestIndexRepositoryEnumerator Enumerator() =>
        new(this._connections, this._scopes, this._registry, NullLogger<PullRequestIndexRepositoryEnumerator>.Instance);

    private void Arrange(IReadOnlyList<ClientScmConnectionDto> connections, params (Guid ConnectionId, IReadOnlyList<ClientScmScopeDto> Scopes)[] scopes)
    {
        this._connections.GetByClientIdAsync(this._clientId, Arg.Any<CancellationToken>()).Returns(connections);
        foreach (var (connectionId, connectionScopes) in scopes)
        {
            this._scopes.GetByConnectionIdAsync(this._clientId, connectionId, Arg.Any<CancellationToken>()).Returns(connectionScopes);
        }
    }

    private IRepositoryDiscoveryProvider Discovery(ScmProvider provider, string? projectLabel)
    {
        var discovery = Substitute.For<IRepositoryDiscoveryProvider>();
        discovery.Provider.Returns(provider);
        discovery.Descriptor.Returns(
            new ConnectionDiscoveryDescriptor(provider, "Owner", projectLabel, [new(ProCursorSourceKind.Repository, "Repository")], false, false));
        discovery.GetConfigurationCoordinates(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<ConnectionDiscoveryScope>(), null)
            .Returns(call => new ConnectionDiscoveryCoordinates(
                null, call.Arg<ConnectionDiscoveryContext>().Host.HostBaseUrl, call.Arg<ConnectionDiscoveryScope>().ScopeKey));
        this._registry.IsRegistered(provider).Returns(true);
        this._registry.GetRepositoryDiscoveryProvider(provider).Returns(discovery);
        return discovery;
    }

    private ClientScmConnectionDto Connection(ScmProvider provider, string host) =>
        new(
            Guid.NewGuid(), this._clientId, provider, host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Connection", true, "verified", null, null,
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private ClientScmScopeDto Scope(Guid connectionId, string type, string externalId, string path) =>
        new(
            Guid.NewGuid(), this._clientId, connectionId, type, externalId, path, externalId, "verified", true, null, null, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
}
