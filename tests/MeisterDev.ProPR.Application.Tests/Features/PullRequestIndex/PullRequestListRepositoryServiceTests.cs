// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

public sealed class PullRequestListRepositoryServiceTests
{
    private const string ForgejoHost = "https://git.example.com";
    private const string AdoHost = "https://dev.azure.com";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IClientScmScopeRepository _scopes = Substitute.For<IClientScmScopeRepository>();
    private readonly IScmProviderRegistry _registry = Substitute.For<IScmProviderRegistry>();
    private readonly IPullRequestListRepositoryStore _store = Substitute.For<IPullRequestListRepositoryStore>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task OrganizationScopeOfAProviderWithoutProjects_OffersItsRepositoriesWithTheHostAndOwnerAsCoordinates()
    {
        var (connection, scope) = this.Arrange(ScmProvider.Forgejo, ForgejoHost, "organization", "acme", "acme");
        var discovery = this.Discovery(ScmProvider.Forgejo, projectLabel: null);
        discovery.ListRepositoriesAsync(Arg.Any<ConnectionDiscoveryContext>(), ForgejoHost, "acme", Arg.Any<CancellationToken>())
            .Returns(
            [
                new RepositoryRef(new ProviderHostRef(ScmProvider.Forgejo, ForgejoHost), "7", "acme", "acme/shop", "shop"),
                new RepositoryRef(new ProviderHostRef(ScmProvider.Forgejo, ForgejoHost), "8", "acme", "acme/billing", "billing")
            ]);
        this._store.ListAsync(this._clientId, connection.Id, Arg.Any<CancellationToken>())
            .Returns([new PullRequestListSelection(Guid.NewGuid(), connection.Id, Repository(scope.Id, ForgejoHost, "acme", "7", "acme/shop"))]);

        var options = await this.Service().GetOptionsAsync(this._clientId, connection.Id, scope.Id, null, default);

        Assert.Equal(new[] { ("acme/billing", false), ("acme/shop", true) }, options.Select(option => (option.Repository.DisplayPath, option.IsSelected)));
        Assert.All(
            options, option =>
            {
                Assert.Equal(ForgejoHost, option.Repository.ProviderScopePath);
                Assert.Equal("acme", option.Repository.ProviderProjectKey);
            });
    }

    [Fact]
    public async Task OrganizationScopeOfAzureDevOps_RecordsTheProjectOfEachRepository_AndShowsTheProjectName()
    {
        var (connection, scope) = this.Arrange(ScmProvider.AzureDevOps, AdoHost, "organization", "meister", $"{AdoHost}/meister");
        var discovery = this.Discovery(ScmProvider.AzureDevOps, projectLabel: "Project");
        discovery.GetConfigurationCoordinates(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<ConnectionDiscoveryScope>(), "project-guid")
            .Returns(new ConnectionDiscoveryCoordinates(scope.Id, $"{AdoHost}/meister", "project-guid"));
        var admin = this.AdminDiscovery(scope.Id, connection.Id);

        var option = Assert.Single(await this.Service().GetOptionsAsync(this._clientId, connection.Id, scope.Id, "project-guid", default));

        Assert.Equal($"{AdoHost}/meister", option.Repository.ProviderScopePath);
        Assert.Equal("project-guid", option.Repository.ProviderProjectKey);
        Assert.Equal("repo-guid", option.Repository.RepositoryId);
        Assert.Equal("Platform", option.Repository.OwnerDisplayName);
        Assert.Equal("Platform/propr", option.Repository.DisplayPath);
        await admin.Received(1).ListSourceOptionsAsync(
            this._clientId, scope.Id, "project-guid", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), connection.Id);
    }

    [Fact]
    public async Task AnAzureDevOpsScope_NeedsAProject()
    {
        var (connection, scope) = this.Arrange(ScmProvider.AzureDevOps, AdoHost, "organization", "meister", $"{AdoHost}/meister");
        this.Discovery(ScmProvider.AzureDevOps, projectLabel: "Project");

        await Assert.ThrowsAsync<InvalidOperationException>(() => this.Service().GetOptionsAsync(this._clientId, connection.Id, scope.Id, null, default));
    }

    [Fact]
    public async Task ARepositoryScope_OffersItsOneRepository_WithoutAProviderRequest()
    {
        var (connection, scope) = this.Arrange(ScmProvider.Forgejo, ForgejoHost, "repository", "42", "acme/shop");
        var discovery = this.Discovery(ScmProvider.Forgejo, projectLabel: null);

        var option = Assert.Single(await this.Service().GetOptionsAsync(this._clientId, connection.Id, scope.Id, null, default));

        Assert.Equal("42", option.Repository.RepositoryId);
        Assert.Equal("acme", option.Repository.ProviderProjectKey);
        Assert.Equal("shop", option.Repository.RepositoryName);
        await discovery.DidNotReceive().ListRepositoriesAsync(
            Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Select_StoresTheChosenRepositoriesWithTheirCoordinates_ForTheProjectOfTheScope()
    {
        var (connection, scope) = this.Arrange(ScmProvider.AzureDevOps, AdoHost, "organization", "meister", $"{AdoHost}/meister");
        var discovery = this.Discovery(ScmProvider.AzureDevOps, projectLabel: "Project");
        discovery.GetConfigurationCoordinates(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<ConnectionDiscoveryScope>(), "project-guid")
            .Returns(new ConnectionDiscoveryCoordinates(scope.Id, $"{AdoHost}/meister", "project-guid"));
        this.AdminDiscovery(scope.Id, connection.Id);

        await this.Service().SelectAsync(this._clientId, connection.Id, scope.Id, "project-guid", ["REPO-GUID"], default);

        await this._store.Received(1).ReplaceAsync(
            this._clientId,
            scope.Id,
            "project-guid",
            Arg.Is<IReadOnlyList<PullRequestListRepository>>(repositories =>
                repositories.Count == 1 && repositories[0].RepositoryId == "repo-guid" && repositories[0].DisplayPath == "Platform/propr"),
            this._clock.GetUtcNow(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Select_RefusesARepositoryThatTheScopeDoesNotReach_AndStoresNothing()
    {
        var (connection, scope) = this.Arrange(ScmProvider.Forgejo, ForgejoHost, "organization", "acme", "acme");
        var discovery = this.Discovery(ScmProvider.Forgejo, projectLabel: null);
        discovery.ListRepositoriesAsync(Arg.Any<ConnectionDiscoveryContext>(), ForgejoHost, "acme", Arg.Any<CancellationToken>())
            .Returns([new RepositoryRef(new ProviderHostRef(ScmProvider.Forgejo, ForgejoHost), "7", "acme", "acme/shop", "shop")]);

        await Assert.ThrowsAsync<ArgumentException>(() => this.Service().SelectAsync(this._clientId, connection.Id, scope.Id, null, ["7", "99"], default));

        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default, default, default!, default!, default, default);
    }

    [Fact]
    public async Task AScopeOfAnotherConnection_IsNotFound()
    {
        var (connection, _) = this.Arrange(ScmProvider.Forgejo, ForgejoHost, "organization", "acme", "acme");
        this.Discovery(ScmProvider.Forgejo, projectLabel: null);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => this.Service().GetOptionsAsync(this._clientId, connection.Id, Guid.NewGuid(), null, default));
    }

    private static PullRequestListRepository Repository(Guid scopeId, string scopePath, string projectKey, string repositoryId, string displayPath) =>
        new(scopeId, scopePath, projectKey, repositoryId, projectKey, displayPath, displayPath.Split('/')[1], projectKey, displayPath);

    private PullRequestListRepositoryService Service() => new(this._connections, this._scopes, this._registry, this._store, this._clock);

    private (ClientScmConnectionDto Connection, ClientScmScopeDto Scope) Arrange(
        ScmProvider provider,
        string host,
        string scopeType,
        string externalId,
        string path)
    {
        var connection = new ClientScmConnectionDto(
            Guid.NewGuid(), this._clientId, provider, host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Connection", true, "verified", null, null,
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var scope = new ClientScmScopeDto(
            Guid.NewGuid(), this._clientId, connection.Id, scopeType, externalId, path, externalId, "verified", true, null, null, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        this._connections.GetByIdAsync(this._clientId, connection.Id, Arg.Any<CancellationToken>()).Returns(connection);
        this._scopes.GetByIdAsync(this._clientId, connection.Id, scope.Id, Arg.Any<CancellationToken>()).Returns(scope);
        this._store.ListAsync(this._clientId, connection.Id, Arg.Any<CancellationToken>()).Returns([]);
        return (connection, scope);
    }

    private IProviderAdminDiscoveryService AdminDiscovery(Guid scopeId, Guid connectionId)
    {
        var admin = Substitute.For<IProviderAdminDiscoveryService>();
        admin.Provider.Returns(ScmProvider.AzureDevOps);
        admin.ListProjectOptionsAsync(this._clientId, scopeId, Arg.Any<CancellationToken>(), connectionId)
            .Returns([new ScmDiscoveryProjectOption(scopeId, "project-guid", "Platform")]);
        admin.ListSourceOptionsAsync(this._clientId, scopeId, "project-guid", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), connectionId)
            .Returns([new ScmDiscoverySourceOption("repository", new CanonicalSourceReferenceDto("azureDevOps", "repo-guid"), "propr", "main")]);
        this._registry.GetProviderAdminDiscoveryService(ScmProvider.AzureDevOps).Returns(admin);
        return admin;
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
}
