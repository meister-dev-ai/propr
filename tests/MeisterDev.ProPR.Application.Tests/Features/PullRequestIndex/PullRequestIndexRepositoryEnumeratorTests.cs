// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

public sealed class PullRequestIndexRepositoryEnumeratorTests
{
    private const string ForgejoHost = "https://git.example.com";
    private const string AdoHost = "https://dev.azure.com";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IClientScmScopeRepository _scopes = Substitute.For<IClientScmScopeRepository>();
    private readonly IScmProviderRegistry _registry = Substitute.For<IScmProviderRegistry>();
    private readonly IPullRequestListRepositoryStore _selections = Substitute.For<IPullRequestListRepositoryStore>();

    [Fact]
    public async Task AClientWithoutASelection_ListsNoRepository_AndReadsNoConnection()
    {
        this._selections.ListAsync(this._clientId, null, Arg.Any<CancellationToken>()).Returns([]);

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        Assert.Empty(result.Repositories);
        Assert.Null(result.Failure);
        await this._connections.DidNotReceive().GetByClientIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SelectedRepositories_AreListedWithTheStoredCoordinates_WithoutAProviderRequest()
    {
        var connection = this.Connection(ScmProvider.AzureDevOps, AdoHost);
        var scope = this.Scope(connection.Id);
        this.Arrange([connection], (connection.Id, [scope]));
        this._selections.ListAsync(this._clientId, null, Arg.Any<CancellationToken>())
            .Returns([this.Selection(connection.Id, scope.Id, "repo-guid", "project-guid", "Platform/propr")]);

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        var repository = Assert.Single(result.Repositories);
        Assert.Null(result.Failure);
        Assert.Equal(connection.Id, repository.ConnectionId);
        Assert.Equal(ScmProvider.AzureDevOps, repository.Provider);
        Assert.Equal($"{AdoHost}/meister", repository.ProviderScopePath);
        Assert.Equal("project-guid", repository.ProviderProjectKey);
        Assert.Equal("repo-guid", repository.RepositoryId);
        Assert.Equal("Platform/propr", repository.DisplayPath);
        Assert.Equal([scope.Id], repository.ScopeIds);
        this._registry.DidNotReceive().GetRepositoryDiscoveryProvider(Arg.Any<ScmProvider>());
        this._registry.DidNotReceive().GetProviderAdminDiscoveryService(Arg.Any<ScmProvider>());
    }

    // A repository whose scope is disabled or whose connection is inactive is left out. The enumeration is complete, so the
    // index removes its source in the same way as for a repository that is no longer selected.
    [Fact]
    public async Task SelectionsOfDisabledScopesAndInactiveConnections_AreLeftOut()
    {
        var active = this.Connection(ScmProvider.Forgejo, ForgejoHost);
        var inactive = this.Connection(ScmProvider.Forgejo, ForgejoHost) with { IsActive = false };
        var enabled = this.Scope(active.Id);
        var disabled = this.Scope(active.Id) with { IsEnabled = false };
        var inactiveScope = this.Scope(inactive.Id);
        this.Arrange([active, inactive], (active.Id, [enabled, disabled]), (inactive.Id, [inactiveScope]));
        this._selections.ListAsync(this._clientId, null, Arg.Any<CancellationToken>())
            .Returns(
            [
                this.Selection(active.Id, enabled.Id, "7", "acme", "acme/shop"),
                this.Selection(active.Id, disabled.Id, "8", "acme", "acme/billing"),
                this.Selection(inactive.Id, inactiveScope.Id, "9", "acme", "acme/infra")
            ]);

        var result = await this.Enumerator().ListAsync(this._clientId, default);

        Assert.Equal("acme/shop", Assert.Single(result.Repositories).DisplayPath);
        Assert.Null(result.Failure);
        await this._scopes.DidNotReceive().GetByConnectionIdAsync(this._clientId, inactive.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARepositoryThatTwoScopesSelect_IsListedOnceWithTheIdentifiersOfBothScopes()
    {
        var connection = this.Connection(ScmProvider.Forgejo, ForgejoHost);
        var organization = this.Scope(connection.Id);
        var repositoryScope = this.Scope(connection.Id) with { ScopeType = "repository" };
        this.Arrange([connection], (connection.Id, [organization, repositoryScope]));
        this._selections.ListAsync(this._clientId, null, Arg.Any<CancellationToken>())
            .Returns(
            [
                this.Selection(connection.Id, organization.Id, "42", "acme", "acme/shop"),
                this.Selection(connection.Id, repositoryScope.Id, "42", "acme", "acme/shop")
            ]);

        var repository = Assert.Single((await this.Enumerator().ListAsync(this._clientId, default)).Repositories);

        Assert.Equal(new[] { organization.Id, repositoryScope.Id }.Order(), repository.ScopeIds!.Order());
    }

    private PullRequestIndexRepositoryEnumerator Enumerator() => new(this._connections, this._scopes, this._registry, this._selections);

    private void Arrange(IReadOnlyList<ClientScmConnectionDto> connections, params (Guid ConnectionId, IReadOnlyList<ClientScmScopeDto> Scopes)[] scopes)
    {
        this._connections.GetByClientIdAsync(this._clientId, Arg.Any<CancellationToken>()).Returns(connections);
        foreach (var connection in connections)
        {
            this._registry.IsRegistered(connection.ProviderFamily).Returns(true);
        }

        foreach (var (connectionId, connectionScopes) in scopes)
        {
            this._scopes.GetByConnectionIdAsync(this._clientId, connectionId, Arg.Any<CancellationToken>()).Returns(connectionScopes);
        }
    }

    private PullRequestListSelection Selection(Guid connectionId, Guid scopeId, string repositoryId, string projectKey, string displayPath)
    {
        var owner = displayPath.Split('/')[0];
        var scopePath = projectKey == "project-guid" ? $"{AdoHost}/meister" : ForgejoHost;
        return new PullRequestListSelection(
            Guid.NewGuid(),
            connectionId,
            new PullRequestListRepository(scopeId, scopePath, projectKey, repositoryId, owner, displayPath, displayPath.Split('/')[1], owner, displayPath));
    }

    private ClientScmConnectionDto Connection(ScmProvider provider, string host) =>
        new(
            Guid.NewGuid(), this._clientId, provider, host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Connection", true, "verified", null, null,
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private ClientScmScopeDto Scope(Guid connectionId) =>
        new(
            Guid.NewGuid(), this._clientId, connectionId, "organization", "acme", "acme", "acme", "verified", true, null, null, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
}
