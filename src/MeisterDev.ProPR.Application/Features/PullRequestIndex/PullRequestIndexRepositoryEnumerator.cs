// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>
///     Enumerates the repositories that administrators selected for the pull request list in the enabled scopes of a
///     client's active connections.
/// </summary>
/// <remarks>
///     The selection stores the coordinates and the names that the repository discovery gave when an administrator selected
///     the repository, so the enumeration makes no provider request. A connection without a selection adds no repository.
///     A repository whose scope is disabled or whose connection is inactive is left out, and the next enumeration removes
///     its source.
/// </remarks>
public sealed class PullRequestIndexRepositoryEnumerator(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    IScmProviderRegistry providerRegistry,
    IPullRequestListRepositoryStore selectionStore) : IPullRequestIndexRepositoryEnumerator
{
    /// <inheritdoc />
    public async Task<PullRequestIndexEnumeration> ListAsync(Guid clientId, CancellationToken ct)
    {
        var selections = await selectionStore.ListAsync(clientId, null, ct).ConfigureAwait(false);
        if (selections.Count == 0)
        {
            return new PullRequestIndexEnumeration([], null);
        }

        var repositories = new Dictionary<string, PullRequestIndexRepository>(StringComparer.OrdinalIgnoreCase);

        // A repository that two scopes of the client select keeps the identifiers of both, so it still counts as reachable
        // through the other scope when an administrator disables one of them.
        var scopeIds = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        var connections = await connectionRepository.GetByClientIdAsync(clientId, ct).ConfigureAwait(false);
        foreach (var connection in connections.Where(connection => connection.IsActive && providerRegistry.IsRegistered(connection.ProviderFamily)))
        {
            var enabled = (await scopeRepository.GetByConnectionIdAsync(clientId, connection.Id, ct).ConfigureAwait(false))
                .Where(scope => scope.IsEnabled)
                .Select(scope => scope.Id)
                .ToHashSet();
            var host = new ProviderHostRef(connection.ProviderFamily, connection.HostBaseUrl).HostBaseUrl;
            foreach (var selection in selections.Where(selection => selection.ConnectionId == connection.Id && enabled.Contains(selection.Repository.ScopeId)))
            {
                var selected = selection.Repository;
                var repository = new PullRequestIndexRepository(
                    connection.Id, connection.ProviderFamily, host, selected.ProviderScopePath, selected.ProviderProjectKey, selected.RepositoryId,
                    selected.RepositoryOwner, selected.RepositoryPath, selected.RepositoryName, selected.OwnerDisplayName, selected.DisplayPath);
                var key = string.Join(
                    '|', repository.Provider, repository.HostBaseUrl, repository.ProviderScopePath, repository.ProviderProjectKey, repository.RepositoryId);
                if (repositories.TryAdd(key, repository))
                {
                    scopeIds[key] = [];
                }

                if (!scopeIds[key].Contains(selected.ScopeId))
                {
                    scopeIds[key].Add(selected.ScopeId);
                }
            }
        }

        return new PullRequestIndexEnumeration(
            repositories.Select(pair => pair.Value with { ScopeIds = scopeIds[pair.Key] }).ToList(),
            null);
    }
}
