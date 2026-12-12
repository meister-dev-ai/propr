// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>
///     Enumerates the repositories of a client's enabled scopes through the repository discovery of each provider,
///     and derives the coordinates that a crawl configuration of the same scope would record on its review jobs.
/// </summary>
public sealed partial class PullRequestIndexRepositoryEnumerator(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    IScmProviderRegistry providerRegistry,
    ILogger<PullRequestIndexRepositoryEnumerator> logger) : IPullRequestIndexRepositoryEnumerator
{
    private const string OrganizationScope = "organization";
    private const string RepositoryScope = "repository";

    /// <inheritdoc />
    public async Task<PullRequestIndexEnumeration> ListAsync(Guid clientId, CancellationToken ct)
    {
        var repositories = new Dictionary<string, PullRequestIndexRepository>(StringComparer.OrdinalIgnoreCase);

        // A repository that two scopes list, such as an organization scope and a repository scope, keeps the identifiers
        // of both, so it still counts as reachable through the other scope when an administrator disables one of them.
        var scopeIds = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        string? failure = null;

        var connections = await connectionRepository.GetByClientIdAsync(clientId, ct).ConfigureAwait(false);
        foreach (var connection in connections.Where(connection => connection.IsActive && providerRegistry.IsRegistered(connection.ProviderFamily)))
        {
            var host = new ProviderHostRef(connection.ProviderFamily, connection.HostBaseUrl);
            var context = new ConnectionDiscoveryContext(clientId, connection.Id, host);
            var discovery = providerRegistry.GetRepositoryDiscoveryProvider(connection.ProviderFamily);
            var scopes = await scopeRepository.GetByConnectionIdAsync(clientId, connection.Id, ct).ConfigureAwait(false);

            foreach (var scope in scopes.Where(scope => scope.IsEnabled))
            {
                try
                {
                    var listing = await this.ListScopeAsync(discovery, context, scope, ct).ConfigureAwait(false);
                    foreach (var repository in listing.Repositories)
                    {
                        var key = string.Join(
                            '|', repository.Provider, repository.HostBaseUrl, repository.ProviderScopePath,
                            repository.ProviderProjectKey, repository.RepositoryId);
                        if (repositories.TryAdd(key, repository))
                        {
                            scopeIds[key] = [];
                        }

                        if (!scopeIds[key].Contains(scope.Id))
                        {
                            scopeIds[key].Add(scope.Id);
                        }
                    }

                    failure ??= listing.Failure;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogScopeFailed(logger, clientId, scope.Id, ex);
                    failure ??= $"The repositories of {scope.DisplayName} could not be listed: {ex.Message}";
                }
            }
        }

        return new PullRequestIndexEnumeration(
            repositories.Select(pair => pair.Value with { ScopeIds = scopeIds[pair.Key] }).ToList(),
            failure);
    }

    private async Task<ScopeListing> ListScopeAsync(
        IRepositoryDiscoveryProvider discovery,
        ConnectionDiscoveryContext context,
        ClientScmScopeDto scope,
        CancellationToken ct)
    {
        if (scope.ScopeType.Equals(RepositoryScope, StringComparison.OrdinalIgnoreCase))
        {
            return new ScopeListing(ListRepositoryScope(discovery, context, scope), null);
        }

        if (!scope.ScopeType.Equals(OrganizationScope, StringComparison.OrdinalIgnoreCase))
        {
            return new ScopeListing([], null);
        }

        // A provider with projects (Azure DevOps) records the organization URL and the project of each repository;
        // the other providers record the host and the owner that the scope names.
        if (discovery.Descriptor.ProjectLabel is not null)
        {
            return await this.ListProjectScopeAsync(discovery, context, scope, ct).ConfigureAwait(false);
        }

        var coordinates = discovery.GetConfigurationCoordinates(
            context, new ConnectionDiscoveryScope(scope.ExternalScopeId, scope.DisplayName, scope.Id), null);
        var repositories = await discovery.ListRepositoriesAsync(context, coordinates.ProviderScopePath, coordinates.ProviderProjectKey, ct)
            .ConfigureAwait(false);
        return new ScopeListing(repositories.Select(repository => ToIndexRepository(context, coordinates, repository)).ToList(), null);
    }

    // The projects and repositories of an organization scope are read with the credentials of the connection that the
    // scope belongs to. Two connections of a client can save the same organization, for example with different
    // accounts, and each lists what its own credentials reach. A project whose repositories cannot be listed does not
    // stop the other projects; the listing then carries the first such failure, so the enumeration counts as
    // incomplete and the stored repositories of that project stay.
    private async Task<ScopeListing> ListProjectScopeAsync(
        IRepositoryDiscoveryProvider discovery,
        ConnectionDiscoveryContext context,
        ClientScmScopeDto scope,
        CancellationToken ct)
    {
        var adminDiscovery = providerRegistry.GetProviderAdminDiscoveryService(context.Host.Provider);
        var savedScope = new ConnectionDiscoveryScope(scope.ScopePath, scope.DisplayName, scope.Id);
        var repositories = new List<PullRequestIndexRepository>();
        string? failure = null;
        var projects = await adminDiscovery.ListProjectOptionsAsync(context.ClientId, scope.Id, ct, context.ConnectionId).ConfigureAwait(false);
        foreach (var project in projects)
        {
            var coordinates = discovery.GetConfigurationCoordinates(context, savedScope, project.ProjectId);
            IReadOnlyList<ScmDiscoverySourceOption> sources;
            try
            {
                sources = await adminDiscovery.ListSourceOptionsAsync(
                        context.ClientId, scope.Id, project.ProjectId, ProCursorSourceKind.Repository, ct, context.ConnectionId)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogProjectFailed(logger, context.ClientId, scope.Id, project.ProjectId, ex);
                failure ??= $"The repositories of {scope.DisplayName}/{project.ProjectName} could not be listed: {ex.Message}";
                continue;
            }

            repositories.AddRange(
                sources.Select(source => ToIndexRepository(
                    context,
                    coordinates,
                    new RepositoryRef(
                        context.Host, source.CanonicalSourceRef.Value, project.ProjectId, project.ProjectId, source.DisplayName,
                        project.ProjectName))));
        }

        return new ScopeListing(repositories, failure);
    }

    // A repository scope names one repository by its identifier and its path below the owner.
    private static IReadOnlyList<PullRequestIndexRepository> ListRepositoryScope(
        IRepositoryDiscoveryProvider discovery,
        ConnectionDiscoveryContext context,
        ClientScmScopeDto scope)
    {
        var path = scope.ScopePath.Trim('/');
        var separator = path.LastIndexOf('/');
        if (discovery.Descriptor.ProjectLabel is not null || separator <= 0 || string.IsNullOrWhiteSpace(scope.ExternalScopeId))
        {
            return [];
        }

        var owner = path[..separator];
        var coordinates = discovery.GetConfigurationCoordinates(context, new ConnectionDiscoveryScope(owner, owner, scope.Id), null);
        var repository = new RepositoryRef(context.Host, scope.ExternalScopeId, owner, path, path[(separator + 1)..]);
        return [ToIndexRepository(context, coordinates, repository)];
    }

    private static PullRequestIndexRepository ToIndexRepository(
        ConnectionDiscoveryContext context,
        ConnectionDiscoveryCoordinates coordinates,
        RepositoryRef repository) =>
        new(
            context.ConnectionId,
            context.Host.Provider,
            context.Host.HostBaseUrl,
            coordinates.ProviderScopePath,
            coordinates.ProviderProjectKey,
            repository.ExternalRepositoryId,
            repository.OwnerOrNamespace,
            repository.ProjectPath,
            repository.RepositoryName,
            repository.ProjectDisplayName ?? repository.OwnerOrNamespace,
            repository.ProjectDisplayName is { } project ? $"{project}/{repository.RepositoryName}" : repository.ProjectPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pull request index could not list the repositories of scope {ScopeId} of client {ClientId}.")]
    private static partial void LogScopeFailed(ILogger logger, Guid clientId, Guid scopeId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The pull request index could not list the repositories of project {ProjectId} in scope {ScopeId} of client {ClientId}.")]
    private static partial void LogProjectFailed(ILogger logger, Guid clientId, Guid scopeId, string projectId, Exception ex);

    // The repositories of a scope, and the first failure when some of them could not be listed.
    private sealed record ScopeListing(IReadOnlyList<PullRequestIndexRepository> Repositories, string? Failure);
}
