// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>A repository that an administrator selected for the pull request list, or that the repository discovery offers.</summary>
/// <param name="ScopeId">The scope of the SCM connection that reaches the repository.</param>
/// <param name="ProviderScopePath">The scope coordinate that review jobs of the client record for the repository.</param>
/// <param name="ProviderProjectKey">The project coordinate that review jobs of the client record for the repository.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="RepositoryOwner">The owner, namespace or project of the repository.</param>
/// <param name="RepositoryPath">The path of the repository.</param>
/// <param name="RepositoryName">The name of the repository.</param>
/// <param name="OwnerDisplayName">The name of the owner as the UI shows it, such as the Azure DevOps project name.</param>
/// <param name="DisplayPath">The path of the repository as the UI shows it, such as Project/repository.</param>
public sealed record PullRequestListRepository(
    Guid ScopeId,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string RepositoryOwner,
    string RepositoryPath,
    string RepositoryName,
    string OwnerDisplayName,
    string DisplayPath);

/// <summary>A stored selection of a repository for the pull request list.</summary>
/// <param name="Id">The identifier of the selection.</param>
/// <param name="ConnectionId">The SCM connection of the scope.</param>
/// <param name="Repository">The repository.</param>
public sealed record PullRequestListSelection(Guid Id, Guid ConnectionId, PullRequestListRepository Repository);

/// <summary>Stores the repositories that administrators selected for the pull request list of a client.</summary>
public interface IPullRequestListRepositoryStore
{
    /// <summary>Reads the selected repositories of a client, of one connection when <paramref name="connectionId" /> is given.</summary>
    Task<IReadOnlyList<PullRequestListSelection>> ListAsync(Guid clientId, Guid? connectionId, CancellationToken ct);

    /// <summary>Counts the selected repositories of each of the given clients; a client without a selection is missing.</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct);

    /// <summary>
    ///     Replaces the selected repositories of one scope and one project coordinate with <paramref name="repositories" />,
    ///     so the selections of the other projects of the scope stay. A change of the selection makes the next enumeration
    ///     of the client due at <paramref name="now" />.
    /// </summary>
    Task ReplaceAsync(
        Guid clientId,
        Guid scopeId,
        string providerProjectKey,
        IReadOnlyList<PullRequestListRepository> repositories,
        DateTimeOffset now,
        CancellationToken ct);

    /// <summary>Removes one selection of a connection of the client.</summary>
    /// <returns>True when the selection existed.</returns>
    Task<bool> RemoveAsync(Guid clientId, Guid connectionId, Guid selectionId, DateTimeOffset now, CancellationToken ct);
}
