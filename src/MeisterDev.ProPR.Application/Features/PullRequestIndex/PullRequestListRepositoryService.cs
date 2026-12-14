// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>The selection of the repositories of one SCM connection for the pull request list.</summary>
/// <param name="ProjectLabel">
///     The name of the project level of the provider, such as Project for Azure DevOps, or null when the provider lists the
///     repositories of a scope without projects.
/// </param>
/// <param name="Repositories">The selected repositories.</param>
public sealed record PullRequestListConnectionSelection(string? ProjectLabel, IReadOnlyList<PullRequestListSelection> Repositories);

/// <summary>A repository that the repository discovery offers for the pull request list.</summary>
/// <param name="Repository">The repository with the coordinates that the index records.</param>
/// <param name="IsSelected">Whether the repository is selected.</param>
public sealed record PullRequestListRepositoryOption(PullRequestListRepository Repository, bool IsSelected);

/// <summary>
///     Reads and changes the repositories that an administrator selected for the pull request list. The options come from
///     the repository discovery of the provider, which runs only when the settings ask for them; the pull request index
///     reads the stored selection and makes no discovery request.
/// </summary>
public sealed class PullRequestListRepositoryService(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    IScmProviderRegistry providerRegistry,
    IPullRequestListRepositoryStore store,
    TimeProvider clock)
{
    private const string OrganizationScope = "organization";
    private const string RepositoryScope = "repository";

    /// <summary>Reads the selected repositories of a connection.</summary>
    /// <exception cref="KeyNotFoundException">The connection does not belong to the client.</exception>
    public async Task<PullRequestListConnectionSelection> GetAsync(Guid clientId, Guid connectionId, CancellationToken ct)
    {
        var connection = await this.ConnectionAsync(clientId, connectionId, ct).ConfigureAwait(false);
        var projectLabel = providerRegistry.IsRegistered(connection.ProviderFamily)
            ? providerRegistry.GetRepositoryDiscoveryProvider(connection.ProviderFamily).Descriptor.ProjectLabel
            : null;
        return new PullRequestListConnectionSelection(projectLabel, await store.ListAsync(clientId, connectionId, ct).ConfigureAwait(false));
    }

    /// <summary>Lists the projects of an organization scope of a provider with projects.</summary>
    /// <exception cref="KeyNotFoundException">The connection or the scope does not belong to the client.</exception>
    /// <exception cref="InvalidOperationException">The provider has no projects or refused the listing.</exception>
    public async Task<IReadOnlyList<ScmDiscoveryProjectOption>> GetProjectsAsync(Guid clientId, Guid connectionId, Guid scopeId, CancellationToken ct)
    {
        var (connection, scope, discovery) = await this.ScopeAsync(clientId, connectionId, scopeId, ct).ConfigureAwait(false);
        if (discovery.Descriptor.ProjectLabel is null || !scope.ScopeType.Equals(OrganizationScope, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The scope has no projects.");
        }

        return await providerRegistry.GetProviderAdminDiscoveryService(connection.ProviderFamily)
            .ListProjectOptionsAsync(clientId, scope.Id, ct, connection.Id)
            .ConfigureAwait(false);
    }

    /// <summary>Lists the repositories of a scope, and of a project of the scope for a provider with projects, with their selection.</summary>
    /// <exception cref="KeyNotFoundException">The connection or the scope does not belong to the client.</exception>
    /// <exception cref="InvalidOperationException">The scope needs a project, or the provider refused the listing.</exception>
    public async Task<IReadOnlyList<PullRequestListRepositoryOption>> GetOptionsAsync(
        Guid clientId,
        Guid connectionId,
        Guid scopeId,
        string? projectId,
        CancellationToken ct)
    {
        var (connection, scope, discovery) = await this.ScopeAsync(clientId, connectionId, scopeId, ct).ConfigureAwait(false);
        var repositories = await this.ListRepositoriesAsync(connection, scope, discovery, projectId, ct).ConfigureAwait(false);
        var selected = (await store.ListAsync(clientId, connectionId, ct).ConfigureAwait(false))
            .Where(selection => selection.Repository.ScopeId == scope.Id)
            .Select(selection => Key(selection.Repository))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return repositories
            .OrderBy(repository => repository.DisplayPath, StringComparer.OrdinalIgnoreCase)
            .Select(repository => new PullRequestListRepositoryOption(repository, selected.Contains(Key(repository))))
            .ToList();
    }

    /// <summary>
    ///     Replaces the selected repositories of a scope, and of a project of the scope for a provider with projects, with
    ///     the given repositories. The selections of the other projects of the scope stay.
    /// </summary>
    /// <returns>The selected repositories of the connection after the change.</returns>
    /// <exception cref="KeyNotFoundException">The connection or the scope does not belong to the client.</exception>
    /// <exception cref="ArgumentException">A repository is not among the repositories of the scope or the project.</exception>
    /// <exception cref="InvalidOperationException">The scope needs a project, or the provider refused the listing.</exception>
    public async Task<IReadOnlyList<PullRequestListSelection>> SelectAsync(
        Guid clientId,
        Guid connectionId,
        Guid scopeId,
        string? projectId,
        IReadOnlyCollection<string> repositoryIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repositoryIds);
        var (connection, scope, discovery) = await this.ScopeAsync(clientId, connectionId, scopeId, ct).ConfigureAwait(false);
        var coordinates = Coordinates(connection, scope, discovery, projectId);
        var repositories = await this.ListRepositoriesAsync(connection, scope, discovery, projectId, ct).ConfigureAwait(false);
        var byId = repositories.ToDictionary(repository => repository.RepositoryId, StringComparer.OrdinalIgnoreCase);
        var unknown = repositoryIds.Where(id => !byId.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            throw new ArgumentException("A selected repository is not among the repositories of the scope.", nameof(repositoryIds));
        }

        await store.ReplaceAsync(clientId, scope.Id, coordinates.ProviderProjectKey, repositoryIds.Select(id => byId[id]).ToList(), clock.GetUtcNow(), ct)
            .ConfigureAwait(false);
        return await store.ListAsync(clientId, connectionId, ct).ConfigureAwait(false);
    }

    /// <summary>Removes one selected repository of a connection.</summary>
    /// <returns>True when the selection existed.</returns>
    public Task<bool> RemoveAsync(Guid clientId, Guid connectionId, Guid selectionId, CancellationToken ct) =>
        store.RemoveAsync(clientId, connectionId, selectionId, clock.GetUtcNow(), ct);

    private static string Key(PullRequestListRepository repository) => $"{repository.ProviderProjectKey}|{repository.RepositoryId}";

    // A provider with projects (Azure DevOps) lists the repositories of one project of an organization scope, and the
    // index records the organization URL and the project. The other providers list the repositories of the owner that an
    // organization scope names, and a repository scope names one repository by its identifier and its path below the
    // owner. The coordinates are those that a crawl configuration of the same scope records on its review jobs.
    private async Task<IReadOnlyList<PullRequestListRepository>> ListRepositoriesAsync(
        ClientScmConnectionDto connection,
        ClientScmScopeDto scope,
        IRepositoryDiscoveryProvider discovery,
        string? projectId,
        CancellationToken ct)
    {
        var context = Context(connection);
        if (scope.ScopeType.Equals(RepositoryScope, StringComparison.OrdinalIgnoreCase) && discovery.Descriptor.ProjectLabel is null)
        {
            var path = scope.ScopePath.Trim('/');
            var separator = path.LastIndexOf('/');
            if (separator <= 0 || string.IsNullOrWhiteSpace(scope.ExternalScopeId))
            {
                return [];
            }

            var owner = path[..separator];
            var ownerCoordinates = discovery.GetConfigurationCoordinates(context, new ConnectionDiscoveryScope(owner, owner, scope.Id), null);
            return [ToRepository(scope, ownerCoordinates, new RepositoryRef(context.Host, scope.ExternalScopeId, owner, path, path[(separator + 1)..]))];
        }

        var coordinates = Coordinates(connection, scope, discovery, projectId);
        if (discovery.Descriptor.ProjectLabel is null)
        {
            var repositories = await discovery.ListRepositoriesAsync(context, coordinates.ProviderScopePath, coordinates.ProviderProjectKey, ct)
                .ConfigureAwait(false);
            return repositories.Select(repository => ToRepository(scope, coordinates, repository)).ToList();
        }

        var adminDiscovery = providerRegistry.GetProviderAdminDiscoveryService(connection.ProviderFamily);
        var projects = await adminDiscovery.ListProjectOptionsAsync(connection.ClientId, scope.Id, ct, connection.Id).ConfigureAwait(false);
        var project = projects.FirstOrDefault(option => string.Equals(option.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                      ?? throw new KeyNotFoundException("The project is not among the projects of the scope.");
        var sources = await adminDiscovery.ListSourceOptionsAsync(
                connection.ClientId, scope.Id, project.ProjectId, ProCursorSourceKind.Repository, ct, connection.Id)
            .ConfigureAwait(false);
        return sources.Select(source => ToRepository(
                scope,
                coordinates,
                new RepositoryRef(
                    context.Host, source.CanonicalSourceRef.Value, project.ProjectId, project.ProjectId, source.DisplayName, project.ProjectName)))
            .ToList();
    }

    private static ConnectionDiscoveryCoordinates Coordinates(
        ClientScmConnectionDto connection,
        ClientScmScopeDto scope,
        IRepositoryDiscoveryProvider discovery,
        string? projectId)
    {
        var context = Context(connection);
        if (scope.ScopeType.Equals(RepositoryScope, StringComparison.OrdinalIgnoreCase) && discovery.Descriptor.ProjectLabel is null)
        {
            var path = scope.ScopePath.Trim('/');
            var owner = path.Contains('/', StringComparison.Ordinal) ? path[..path.LastIndexOf('/')] : path;
            return discovery.GetConfigurationCoordinates(context, new ConnectionDiscoveryScope(owner, owner, scope.Id), null);
        }

        if (!scope.ScopeType.Equals(OrganizationScope, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Repositories of this scope cannot be selected.");
        }

        if (discovery.Descriptor.ProjectLabel is not null)
        {
            if (string.IsNullOrWhiteSpace(projectId))
            {
                throw new InvalidOperationException($"Select a {discovery.Descriptor.ProjectLabel.ToLowerInvariant()} of the scope.");
            }

            return discovery.GetConfigurationCoordinates(context, new ConnectionDiscoveryScope(scope.ScopePath, scope.DisplayName, scope.Id), projectId);
        }

        return discovery.GetConfigurationCoordinates(context, new ConnectionDiscoveryScope(scope.ExternalScopeId, scope.DisplayName, scope.Id), null);
    }

    private static ConnectionDiscoveryContext Context(ClientScmConnectionDto connection) =>
        new(connection.ClientId, connection.Id, new ProviderHostRef(connection.ProviderFamily, connection.HostBaseUrl));

    private static PullRequestListRepository ToRepository(
        ClientScmScopeDto scope,
        ConnectionDiscoveryCoordinates coordinates,
        RepositoryRef repository) =>
        new(
            scope.Id,
            coordinates.ProviderScopePath,
            coordinates.ProviderProjectKey,
            repository.ExternalRepositoryId,
            repository.OwnerOrNamespace,
            repository.ProjectPath,
            repository.RepositoryName,
            repository.ProjectDisplayName ?? repository.OwnerOrNamespace,
            repository.ProjectDisplayName is { } project ? $"{project}/{repository.RepositoryName}" : repository.ProjectPath);

    private async Task<ClientScmConnectionDto> ConnectionAsync(Guid clientId, Guid connectionId, CancellationToken ct) =>
        await connectionRepository.GetByIdAsync(clientId, connectionId, ct).ConfigureAwait(false) is { } connection && connection.ClientId == clientId
            ? connection
            : throw new KeyNotFoundException("The connection does not belong to the client.");

    private async Task<(ClientScmConnectionDto Connection, ClientScmScopeDto Scope, IRepositoryDiscoveryProvider Discovery)> ScopeAsync(
        Guid clientId,
        Guid connectionId,
        Guid scopeId,
        CancellationToken ct)
    {
        var connection = await this.ConnectionAsync(clientId, connectionId, ct).ConfigureAwait(false);
        var scope = await scopeRepository.GetByIdAsync(clientId, connectionId, scopeId, ct).ConfigureAwait(false);
        if (scope is null || scope.ClientId != clientId || scope.ConnectionId != connectionId)
        {
            throw new KeyNotFoundException("The scope does not belong to the connection.");
        }

        if (!providerRegistry.IsRegistered(connection.ProviderFamily))
        {
            throw new InvalidOperationException("The provider of the connection is not available.");
        }

        return (connection, scope, providerRegistry.GetRepositoryDiscoveryProvider(connection.ProviderFamily));
    }
}
