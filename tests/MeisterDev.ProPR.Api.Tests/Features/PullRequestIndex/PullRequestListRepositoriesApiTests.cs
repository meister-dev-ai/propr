// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Api.Tests.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestIndex;

/// <summary>
///     The repositories of the pull request list are selected per SCM connection of a client. The connection, its scope and
///     the repository discovery are substitutes; the selection is kept in memory.
/// </summary>
public sealed class PullRequestListRepositoriesApiTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>
{
    private const string AdoHost = "https://dev.azure.com";

    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IClientScmScopeRepository _scopes = Substitute.For<IClientScmScopeRepository>();
    private readonly IScmProviderRegistry _registry = Substitute.For<IScmProviderRegistry>();
    private readonly IProviderAdminDiscoveryService _admin = Substitute.For<IProviderAdminDiscoveryService>();
    private readonly InMemorySelectionStore _store = new();

    [Fact]
    public async Task AClientAdministrator_ListsTheProjectsAndRepositories_SelectsSome_AndRemovesOne()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.User);
        var basePath = $"/clients/{scenario.Client}/provider-connections/{scenario.Connection}/pull-request-list";

        var empty = await ReadJsonAsync(await http.GetAsync(basePath));
        Assert.Equal("Project", empty.GetProperty("projectLabel").GetString());
        Assert.Empty(empty.GetProperty("repositories").EnumerateArray());

        var projects = await ReadJsonAsync(await http.GetAsync($"{basePath}/scopes/{scenario.Scope}/projects"));
        Assert.Equal("Platform", Assert.Single(projects.EnumerateArray()).GetProperty("projectName").GetString());

        var options = await ReadJsonAsync(await http.GetAsync($"{basePath}/scopes/{scenario.Scope}/repositories?projectId=project-guid"));
        Assert.Equal(new[] { "Platform/propr", "Platform/web" }, options.EnumerateArray().Select(option => option.GetProperty("displayPath").GetString()));
        Assert.All(options.EnumerateArray(), option => Assert.False(option.GetProperty("isSelected").GetBoolean()));

        var saved = await http.PutAsJsonAsync(
            $"{basePath}/scopes/{scenario.Scope}/repositories", new { projectId = "project-guid", repositoryIds = new[] { "repo-1", "repo-2" } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var selected = (await ReadJsonAsync(saved)).EnumerateArray().ToList();
        Assert.Equal(2, selected.Count);
        Assert.All(selected, selection => Assert.Equal("project-guid", selection.GetProperty("projectKey").GetString()));

        var after = await ReadJsonAsync(await http.GetAsync($"{basePath}/scopes/{scenario.Scope}/repositories?projectId=project-guid"));
        Assert.All(after.EnumerateArray(), option => Assert.True(option.GetProperty("isSelected").GetBoolean()));

        var first = selected[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"{basePath}/repositories/{first}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"{basePath}/repositories/{first}")).StatusCode);
        Assert.Single((await ReadJsonAsync(await http.GetAsync(basePath))).GetProperty("repositories").EnumerateArray());
    }

    [Fact]
    public async Task ARepositoryOutsideTheScope_OrAMissingProject_IsRefused_AndNothingIsStored()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.User);
        var path = $"/clients/{scenario.Client}/provider-connections/{scenario.Connection}/pull-request-list/scopes/{scenario.Scope}/repositories";

        var foreign = await http.PutAsJsonAsync(path, new { projectId = "project-guid", repositoryIds = new[] { "repo-1", "elsewhere" } });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        Assert.Contains("not among the repositories of the scope", await foreign.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{path}?projectId=unknown")).StatusCode);
        Assert.Empty(await this._store.ListAsync(scenario.Client, null, default));
    }

    [Fact]
    public async Task AProviderThatRefusesTheListing_GivesAMessageWithoutTheProviderText()
    {
        var scenario = await this.ScenarioAsync();
        this._admin.ListSourceOptionsAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<ProCursorSourceKind>(), Arg.Any<CancellationToken>(), Arg.Any<Guid?>())
            .ThrowsAsync(new InvalidOperationException("TF400813: secret detail"));
        using var http = this.ClientFor(scenario.User);

        var answer = await http.GetAsync(
            $"/clients/{scenario.Client}/provider-connections/{scenario.Connection}/pull-request-list/scopes/{scenario.Scope}/repositories?projectId=project-guid");

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.DoesNotContain("TF400813", await answer.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AUserWithoutAccessToTheClient_IsRefused_AndAnAnonymousCallerIsUnauthorized()
    {
        var scenario = await this.ScenarioAsync();
        var stranger = await factory.SeedUserAsync($"stranger-{Guid.NewGuid():N}", AppUserRole.User);
        var path = $"/clients/{scenario.Client}/provider-connections/{scenario.Connection}/pull-request-list";
        using var http = this.ClientFor(stranger);

        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(path)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await http.PutAsJsonAsync($"{path}/scopes/{scenario.Scope}/repositories", new { projectId = "project-guid", repositoryIds = new[] { "repo-1" } }))
            .StatusCode);
        Assert.Empty(await this._store.ListAsync(scenario.Client, null, default));

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private HttpClient ClientFor(Guid userId)
    {
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPullRequestListRepositoryStore>();
            services.AddSingleton<IPullRequestListRepositoryStore>(this._store);
            services.RemoveAll<PullRequestListRepositoryService>();
            services.AddScoped(provider => new PullRequestListRepositoryService(
                this._connections, this._scopes, this._registry, this._store, TimeProvider.System));
        }));
        var http = host.CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, AppUserRole.User));
        return http;
    }

    private async Task<Scenario> ScenarioAsync()
    {
        var tenant = await factory.SeedTenantAsync("Acme");
        var client = await factory.SeedClientAsync(tenant, "Client A");
        var user = await factory.SeedUserAsync($"admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(tenant, user, TenantRole.TenantAdministrator);

        var connection = new ClientScmConnectionDto(
            Guid.NewGuid(), client, ScmProvider.AzureDevOps, AdoHost, ScmAuthenticationKind.PersonalAccessToken, null, null, "Azure DevOps", true,
            "verified", null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var scope = new ClientScmScopeDto(
            Guid.NewGuid(), client, connection.Id, "organization", "meister", $"{AdoHost}/meister", "meister", "verified", true, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        this._connections.GetByIdAsync(client, connection.Id, Arg.Any<CancellationToken>()).Returns(connection);
        this._scopes.GetByIdAsync(client, connection.Id, scope.Id, Arg.Any<CancellationToken>()).Returns(scope);
        this._store.MapScope(scope.Id, connection.Id);

        var discovery = Substitute.For<IRepositoryDiscoveryProvider>();
        discovery.Descriptor.Returns(
            new ConnectionDiscoveryDescriptor(
                ScmProvider.AzureDevOps, "Organization", "Project", [new(ProCursorSourceKind.Repository, "Repository")], false, false));
        discovery.GetConfigurationCoordinates(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<ConnectionDiscoveryScope>(), Arg.Any<string?>())
            .Returns(call => new ConnectionDiscoveryCoordinates(scope.Id, $"{AdoHost}/meister", call.ArgAt<string?>(2) ?? string.Empty));
        this._registry.IsRegistered(ScmProvider.AzureDevOps).Returns(true);
        this._registry.GetRepositoryDiscoveryProvider(ScmProvider.AzureDevOps).Returns(discovery);
        this._registry.GetProviderAdminDiscoveryService(ScmProvider.AzureDevOps).Returns(this._admin);
        this._admin.ListProjectOptionsAsync(client, scope.Id, Arg.Any<CancellationToken>(), connection.Id)
            .Returns([new ScmDiscoveryProjectOption(scope.Id, "project-guid", "Platform")]);
        this._admin.ListSourceOptionsAsync(client, scope.Id, "project-guid", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>(), connection.Id)
            .Returns(
            [
                new ScmDiscoverySourceOption("repository", new CanonicalSourceReferenceDto("azureDevOps", "repo-1"), "propr", "main"),
                new ScmDiscoverySourceOption("repository", new CanonicalSourceReferenceDto("azureDevOps", "repo-2"), "web", "main")
            ]);
        return new Scenario(user, client, connection.Id, scope.Id);
    }

    private sealed record Scenario(Guid User, Guid Client, Guid Connection, Guid Scope);

    // Keeps the selection in memory with the rules of the store: a replacement covers one scope and one project, and a
    // removal takes only a selection of the given client and connection.
    private sealed class InMemorySelectionStore : IPullRequestListRepositoryStore
    {
        private readonly List<(Guid ClientId, PullRequestListSelection Selection)> _selections = [];
        private readonly Lock _gate = new();
        private readonly Dictionary<Guid, Guid> _scopeConnections = [];

        public Task<IReadOnlyList<PullRequestListSelection>> ListAsync(Guid clientId, Guid? connectionId, CancellationToken ct)
        {
            lock (this._gate)
            {
                return Task.FromResult<IReadOnlyList<PullRequestListSelection>>(
                    this._selections
                        .Where(entry => entry.ClientId == clientId && (connectionId is null || entry.Selection.ConnectionId == connectionId))
                        .Select(entry => entry.Selection)
                        .ToList());
            }
        }

        public Task<IReadOnlyDictionary<Guid, int>> CountAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct)
        {
            lock (this._gate)
            {
                return Task.FromResult<IReadOnlyDictionary<Guid, int>>(
                    this._selections.Where(entry => clientIds.Contains(entry.ClientId)).GroupBy(entry => entry.ClientId)
                        .ToDictionary(group => group.Key, group => group.Count()));
            }
        }

        public Task ReplaceAsync(
            Guid clientId, Guid scopeId, string providerProjectKey, IReadOnlyList<PullRequestListRepository> repositories, DateTimeOffset now,
            CancellationToken ct)
        {
            lock (this._gate)
            {
                var connectionId = this._scopeConnections.GetValueOrDefault(scopeId);
                this._selections.RemoveAll(entry =>
                    entry.ClientId == clientId && entry.Selection.Repository.ScopeId == scopeId &&
                    entry.Selection.Repository.ProviderProjectKey == providerProjectKey);
                this._selections.AddRange(
                    repositories.Select(repository => (clientId, new PullRequestListSelection(Guid.NewGuid(), connectionId, repository))));
            }

            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(Guid clientId, Guid connectionId, Guid selectionId, DateTimeOffset now, CancellationToken ct)
        {
            lock (this._gate)
            {
                return Task.FromResult(
                    this._selections.RemoveAll(entry =>
                        entry.ClientId == clientId && entry.Selection.ConnectionId == connectionId && entry.Selection.Id == selectionId) == 1);
            }
        }

        public void MapScope(Guid scopeId, Guid connectionId)
        {
            lock (this._gate)
            {
                this._scopeConnections[scopeId] = connectionId;
            }
        }
    }
}
